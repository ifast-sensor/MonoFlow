using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Image_optimization_uploads_share_policy_and_message_retries_keep_processed_hash()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var images=new ImageOptimizer();var data=ImageOptimizationTests.DocumentPhoto();var expected=await images.OptimizeAsync(data);var user=new FixedUser(f.User);var files=new ConversationAttachmentService(user,f.Db,images);var chat=await f.Agent.CreateAsync();var id=await files.UploadAsync(chat,Guid.NewGuid(),"receipt.jpg",new MemoryStream(data));var file=await files.DownloadAsync(id);Assert.Equal(expected.Data,file.Data);Assert.Equal(Convert.ToHexString(SHA256.HashData(expected.Data)),file.Sha256);
  var knowledge=new KnowledgeService(user,f.Db,images:images);var document=await knowledge.UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"资料照片"),"receipt.jpg",new MemoryStream(data));var version=await knowledge.VersionAsync((await knowledge.GetAsync(document)).LatestVersionId,true);Assert.Equal(file.Data,version.Data);
  var ws=new WorkspaceService(user,f.Db,images:images);var p=await ws.ProductAsync(f.Product);await ws.UploadImageAsync(p.Id,p.Version,new MemoryStream(data),"展示照片");var productImage=Assert.Single(await ws.ImagesAsync(p.Id));Assert.True(productImage.Size<file.Size);
  var sales=new SalesService(user,f.Db);var quote=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,UnitPrice=100,Quantity=1}]};await sales.SaveQuoteAsync(quote,Guid.NewGuid());var saved=await sales.QuoteAsync(quote.Id);var attachments=new AttachmentService(user,f.Db,images);var attachment=await attachments.UploadAsync(new(new("quotation",saved.Id,saved.VersionId),saved.Version,Guid.NewGuid(),"其他","",true,true),"receipt.jpg",new MemoryStream(data));Assert.Equal(file.Data,(await attachments.DownloadAsync(attachment)).Data);
  var staged=await FileUploadStaging.StageAsync("phone.jpg",data.Length,new MemoryStream(data),images:images);try{var brain=new MessageFileBrain();var agent=new AgentService(user,f.Db,new ProposalRequestModel(brain));var messageChat=await agent.CreateAsync();var key=Guid.NewGuid();var upload=new ConversationUpload(Guid.NewGuid(),staged.Name,staged.Size,staged.Sha256,()=>File.OpenRead(staged.Path));await agent.SendAsync(messageChat,key,"查看图片",uploads:[upload]);await agent.SendAsync(messageChat,key,"查看图片",uploads:[upload]);Assert.Equal(1,brain.Calls);var actual=Assert.Single((await agent.GetAsync(messageChat)).Turns).Attachments.Single();Assert.Equal(staged.Sha256,actual.Sha256);Assert.Equal(staged.Size,actual.Size);}finally{FileUploadStaging.Delete(staged);}
 });
 [PostgreSqlFact]public Task Image_optimization_tool_reuses_file_permissions_and_returns_reusable_output_for_both_sources()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);var data=ImageOptimizationTests.DocumentPhoto();var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);
  foreach(var kind in new[]{"conversation","knowledge"}){
   var chat=await f.Agent.CreateAsync();Guid id;if(kind=="conversation")id=await files.UploadAsync(chat,Guid.NewGuid(),"photo.jpg",new MemoryStream(data));else{var document=await Knowledge(f).UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"旧照片"),"photo.jpg",new MemoryStream(data));id=(await Knowledge(f).GetAsync(document)).LatestVersionId;}
   var brain=new EditedFileFollowupModel(new OperationSequenceBrain(("optimize_image",new{source=new{kind,id},name="optimized.jpg"})));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),images:new ImageOptimizer());await agent.SendAsync(chat,Guid.NewGuid(),"优化照片，然后重命名");var view=await agent.GetAsync(chat);var generated=Assert.Single(view.Events.SelectMany(e=>e.GeneratedFiles).DistinctBy(x=>x.Id));Assert.Equal("jpg",generated.Format);Assert.True(generated.Size<data.Length);var result=await files.DownloadAsync(generated.Id);Assert.Equal("image/jpeg",result.ContentType);Assert.Equal(Convert.ToHexString(SHA256.HashData(result.Data)),result.Sha256);var proposal=Assert.Single(view.Proposals);Assert.Equal("rename",proposal.Operation);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  }
 });
 [PostgreSqlFact]public Task Image_optimization_tool_noop_creates_no_copy_and_cannot_read_another_chat()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableFileEditing(f);var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var sourceChat=await f.Agent.CreateAsync();var file=await files.UploadAsync(sourceChat,Guid.NewGuid(),"small.jpg",new MemoryStream(ImageOptimizationTests.DocumentPhoto(600,400)));
  foreach(var allowed in new[]{true,false}){var brain=new OperationSequenceBrain(("optimize_image",new{source=new{kind="conversation",id=file}}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),images:new ImageOptimizer());var chat=allowed?sourceChat:await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"优化图片");Assert.Contains(allowed?"unchanged":"blocked",brain.Feedback);Assert.Empty((await agent.GetAsync(chat)).Events.SelectMany(e=>e.GeneratedFiles));}Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));
 });
}

public sealed partial class AgentConversationTests
{
 sealed class CompressedReceiptPlan(Guid shipment,Guid original):IAgentModel
 {
  int stage;public string Feedback="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   AgentModelReply Call(string tool,object args)=>new("",new(Guid.NewGuid().ToString(),tool,JsonSerializer.Serialize(args)));
   if(stage++==0)return Task.FromResult(Call("get_shipment",new{id=shipment}));
   if(stage==2)return Task.FromResult(Call("optimize_image",new{source=new{kind="attachment",id=original},name="receipt-optimized.jpg"}));
   var last=JsonSerializer.SerializeToElement(messages.Last());
   Feedback=last.GetProperty("content").GetString()!;
   if(stage==3)
   {
    using var json=JsonDocument.Parse(Feedback);
    if(!json.RootElement.TryGetProperty("resultId",out var result))return Task.FromResult(new AgentModelReply("处理失败"));
    var file=result.GetGuid();
    var steps=new object[]{
     new{key="attach",tool="prepare_file_attachment",arguments=new{fileId=file,kind="shipment",id=shipment,category="签字回单",description="压缩回单",containsPrices=false}},
     new{key="replace",tool="prepare_attachment_action",arguments=new{action="replace",attachmentId=original,fileId=new Dictionary<string,string>{{"$ref","attach.id"}},reason="优化旧回单文件体积"}},
     new{key="clean",tool="prepare_attachment_action",arguments=new{action="cleanup_replaced",attachmentId=original,reason="清理已替换旧文件"}}
    };
    return Task.FromResult(Call("prepare_operations",new{steps}));
   }
   return Task.FromResult(new AgentModelReply("请核对压缩与替换结果。"));
  }
 }
 [PostgreSqlFact]public Task Image_optimization_reads_document_receipt_then_attaches_replaces_and_cleans_atomically()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await EnableFileEditing(f);
  var (shipping,shipment,_,files)=await ReceivedEvidence(f);
  var originalBytes=ImageOptimizationTests.DocumentPhoto();
  var original=await files.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"签字回单","旧版大图片",false,true),"receipt.jpg",new MemoryStream(originalBytes));
  shipment=await shipping.GetAsync(shipment.Id);await files.LinkReceiptAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),original));
  var brain=new CompressedReceiptPlan(shipment.Id,original);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),images:new ImageOptimizer());
  var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"压缩这张单据回单并替换，清理旧文件");
  var view=await agent.GetAsync(chat);
  var outputs=view.Events.SelectMany(e=>e.GeneratedFiles).DistinctBy(x=>x.Id).ToArray();
  Assert.True(outputs.Length==1,brain.Feedback+" "+JsonSerializer.Serialize(view.Turns.Select(t=>new{t.State,t.Error})));
  var generated=Assert.Single(outputs);
  Assert.True(generated.Size<originalBytes.Length);
  Assert.True(view.Proposals.Count==1,brain.Feedback);
  var proposal=Assert.Single(view.Proposals);Assert.Equal("operations",proposal.Kind);
  // Preparing the combination leaves all original document facts and files in place.
  Assert.NotEmpty((await files.DownloadAsync(original)).Data);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var remaining=await files.ListAsync(new("shipment",shipment.Id));
  Assert.DoesNotContain(remaining,f=>f.Id==original);
  var compressed=Assert.Single(remaining,f=>f.Name=="receipt-optimized.jpg");
  Assert.True(compressed.Evidence);Assert.True(compressed.Size<originalBytes.Length);
  Assert.Equal("received",(await shipping.GetAsync(shipment.Id)).Status);
  Assert.NotEmpty((await new ConversationAttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(generated.Id)).Data);
 });
 [PostgreSqlFact]public Task Image_optimization_document_source_rechecks_read_permissions_and_rejects_mismatched_format()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (_,shipment,_,files)=await ReceivedEvidence(f);
  var original=await files.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"交付照片","",false,true),"photo.jpg",new MemoryStream(ImageOptimizationTests.DocumentPhoto(600,400)));
  var chat=await f.Agent.CreateAsync();var source=new FileEditSource("attachment",original);
  var file=await f.Db.RunBusinessAsync(async db=>await FileEditService.ReadSourceAsync(db,await db.ActorAsync(f.User),chat,source,"image"));
  Assert.NotEmpty(file.Data);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunBusinessAsync(async db=>await FileEditService.ReadSourceAsync(db,await db.ActorAsync(f.User),chat,source,"pdf")));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='shipment.attachment.read'");
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunBusinessAsync(async db=>await FileEditService.ReadSourceAsync(db,await db.ActorAsync(f.User),chat,source,"image")));
 });
}
