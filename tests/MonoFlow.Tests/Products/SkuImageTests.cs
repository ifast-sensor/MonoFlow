using System.Net;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Products;
using MonoFlow.Web.Components.Shared;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static byte[] SkuImageBytes()=>File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","product.png"));
 [PostgreSqlFact] public Task Sku_images_share_files_resolve_fallback_and_guard_removal_and_versions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ws=f.Workspace;var p=await ws.ProductAsync(f.Product);
  await ws.UploadImageAsync(p.Id,p.Version,new MemoryStream(SkuImageBytes()),"型号图");var common=Assert.Single(await ws.ImagesAsync(p.Id));Assert.True(common.IsShared);Assert.True(common.IsCover);
  var sku=Assert.Single(await ws.SpecificationsAsync(p.Id));Assert.Null(sku.ImageId);Assert.Equal(common.Id,sku.DisplayImageId);Assert.Equal("model",sku.ImageScope);
  p=await ws.ProductAsync(p.Id);var second=Cable(p.Id);await ws.SaveSpecificationsAsync(p.Id,p.Version,[second]);
  p=await ws.ProductAsync(p.Id);second=(await ws.SpecificationsAsync(p.Id)).Single(s=>s.Id==second.Id);
  await ws.SaveSpecificationsAsync(p.Id,p.Version,[second],new(second.Id,SkuImageBytes(),"接头识别图"));
  var own=(await ws.ImagesAsync(p.Id)).Single(i=>!i.IsShared);Assert.False(own.IsCover);Assert.Equal(common.Id,(await ws.ImagesAsync(p.Id)).Single(i=>i.IsCover).Id);
  second=(await ws.SpecificationsAsync(p.Id)).Single(s=>s.Id==second.Id);Assert.Equal(own.Id,second.ImageId);Assert.Equal(own.Id,second.DisplayImageId);Assert.Equal("sku",second.ImageScope);
  var page=await ws.SalesSkuPageAsync(new(){Code=second.Code});Assert.Equal(own.Id,Assert.Single(page.Items).DisplayImageId);Assert.Equal("sku",PickerItem.From(page.Items[0]).ImageScope);
  p=await ws.ProductAsync(p.Id);sku=(await ws.SpecificationsAsync(p.Id)).Single(s=>s.Id==sku.Id);sku.ImageId=own.Id;await ws.SaveSpecificationsAsync(p.Id,p.Version,[sku]);Assert.Equal(2,(await ws.ImagesAsync(p.Id)).Count);
  p=await ws.ProductAsync(p.Id);await Assert.ThrowsAsync<RuleViolation>(()=>ws.ChangeImageAsync(p.Id,own.Id,p.Version,"remove","",0));await Assert.ThrowsAsync<RuleViolation>(()=>ws.ChangeImageAsync(p.Id,own.Id,p.Version,"cover","",0));
  var old=p.Version;await ws.ChangeImageAsync(p.Id,common.Id,p.Version,"update","新说明",0);await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveSpecificationsAsync(p.Id,old,[second]));
  p=await ws.ProductAsync(p.Id);var all=(await ws.SpecificationsAsync(p.Id)).ToArray();foreach(var s in all)s.ImageId=null;await ws.SaveSpecificationsAsync(p.Id,p.Version,all);
  Assert.All(await ws.SpecificationsAsync(p.Id),s=>{Assert.Equal(common.Id,s.DisplayImageId);Assert.Equal("model",s.ImageScope);});
  p=await ws.ProductAsync(p.Id);await ws.ChangeImageAsync(p.Id,own.Id,p.Version,"remove","",0);Assert.Single(await ws.ImagesAsync(p.Id));
 });

 [PostgreSqlFact] public Task Sku_image_upload_is_atomic_and_cannot_use_foreign_images_or_bypass_product_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ws=f.Workspace;var p=await ws.ProductAsync(f.Product);var other=new Product{CategoryId=p.CategoryId,Code="OTHER-IMG",Name="另一型号"};await ws.SaveProductAsync(other);other=await ws.ProductAsync(other.Id);await ws.UploadImageAsync(other.Id,other.Version,new MemoryStream(SkuImageBytes()),"另一型号图");var image=Assert.Single(await ws.ImagesAsync(other.Id));
  var sku=Assert.Single(await ws.SpecificationsAsync(p.Id));sku.ImageId=image.Id;await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveSpecificationsAsync(p.Id,p.Version,[sku]));Assert.Null(Assert.Single(await ws.SpecificationsAsync(p.Id)).ImageId);
  // A full private pool makes the upload fail after the SKU save; the whole write rolls back.
  await f.Sql.ExecuteAsync("INSERT INTO product_images(id,company_id,product_id,file_id,caption,is_shared,created_by) SELECT gen_random_uuid(),company_id,@product,file_id,'old',false,created_by FROM product_images CROSS JOIN generate_series(1,100) WHERE id=@image",new{product=p.Id,image=image.Id});
  sku.ImageId=null;sku.Name="不能部分保存";await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveSpecificationsAsync(p.Id,p.Version,[sku],new(sku.Id,SkuImageBytes(),"新图")));
  Assert.NotEqual(sku.Name,Assert.Single(await ws.SpecificationsAsync(p.Id)).Name);Assert.Equal(p.Version,(await ws.ProductAsync(p.Id)).Version);
  var reader=await GroupUser(f,"image-reader",[new("product.view",DataScope.All)]);var readOnly=new WorkspaceService(new FixedUser(reader.Id),f.Db);sku=Assert.Single(await readOnly.SpecificationsAsync(p.Id));await Assert.ThrowsAsync<RuleViolation>(()=>readOnly.SaveSpecificationsAsync(p.Id,p.Version,[sku],new(sku.Id,SkuImageBytes(),"禁止")));
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveSpecificationsAsync(p.Id,p.Version,[sku],new(sku.Id,[1,2,3],"坏图片")));
 });

 [PostgreSqlFact] public Task Xiaoyi_sku_image_assignment_and_clear_reuse_confirmation_and_return_explicit_image_scope()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ws=f.Workspace;var p=await ws.ProductAsync(f.Product);await ws.UploadImageAsync(p.Id,p.Version,new MemoryStream(SkuImageBytes()),"型号图");var image=Assert.Single(await ws.ImagesAsync(p.Id));var sku=Assert.Single(await ws.SpecificationsAsync(p.Id));
  var flow=await PrepareSequence(f,("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_product_image",new{action="assign",productId=p.Id,specificationId=sku.Id,imageId=image.Id}));Assert.Null(Assert.Single(await ws.SpecificationsAsync(p.Id)).ImageId);
  await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);Assert.Equal(image.Id,Assert.Single(await ws.SpecificationsAsync(p.Id)).ImageId);
  var brain=new OperationSequenceBrain(("search_sales_skus",new{search="AGENT-P",page=1}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"看规格图");var response=JsonDocument.Parse(JsonDocument.Parse(brain.Feedback).RootElement.GetProperty("content").GetString()!).RootElement;var evidence=response.GetProperty("items")[0].GetProperty("image");Assert.Equal("sku",evidence.GetProperty("scope").GetString());Assert.False(evidence.GetProperty("contentIncluded").GetBoolean());
  flow=await PrepareSequence(f,("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_product_image",new{action="clear",productId=p.Id,specificationId=sku.Id}));await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);Assert.Equal("model",Assert.Single(await ws.SpecificationsAsync(p.Id)).ImageScope);
  flow=await PrepareSequence(f,("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_product_image",new{action="assign",productId=p.Id,specificationId=sku.Id,imageId=image.Id}));p=await ws.ProductAsync(p.Id);await ws.ChangeImageAsync(p.Id,image.Id,p.Version,"update","变更后",0);await Assert.ThrowsAsync<RuleViolation>(()=>flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash));Assert.Null(Assert.Single(await ws.SpecificationsAsync(p.Id)).ImageId);
 });

 [PostgreSqlFact] public Task Xiaoyi_uploads_a_conversation_image_to_only_the_observed_sku()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"photo.png",new MemoryStream(SkuImageBytes()));
  var brain=new OperationSequenceBrain(("search_sales_skus",new{search="AGENT-P",page=1}),("list_conversation_files",new{}),("prepare_product_image",new{action="add",productId=f.Product,specificationId=sku.Id,fileId=file,caption="接头识别"}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SendAsync(chat,Guid.NewGuid(),"把上传图片设为该规格的识别图");var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Empty(await f.Workspace.ImagesAsync(f.Product));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var image=Assert.Single(await f.Workspace.ImagesAsync(f.Product));Assert.False(image.IsShared);Assert.False(image.IsCover);Assert.Equal(image.Id,Assert.Single(await f.Workspace.SpecificationsAsync(f.Product)).ImageId);
 });
}

public sealed class SkuThumbnailTests
{
 [Theory][InlineData("sku","规格识别图")][InlineData("model","型号示意图")]
 public async Task Image_source_is_visible_in_the_rendered_thumbnail(string scope,string label)
 {
  var id=Guid.NewGuid();using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);await using var services=new ServiceCollection().AddLogging().AddSingleton(text).BuildServiceProvider();await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var html=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<SkuThumbnail>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"ImageId",id},{"Scope",scope},{"Caption","接头图"}}))).ToHtmlString()));
  Assert.Contains(label,html);Assert.Contains("/media/products/"+id,html);Assert.Contains("接头图",html);
 }
 sealed class Js:IJSRuntime {public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);}
}
