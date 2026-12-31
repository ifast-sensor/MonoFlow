using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Knowledge_product_deletion_preserves_linked_documents_by_deactivating_the_model()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadForProductAsync(f.Product,new(id,0,Guid.NewGuid(),"保留说明书"),"private","guide.txt",KnowledgeText("需要保留的产品说明"));var p=await f.Workspace.ProductAsync(f.Product);DeleteItem[] items=[new(p.Id,p.Version)];var preview=Assert.Single(await f.Workspace.PreviewDeleteAsync("product",items));Assert.True(preview.Allowed);Assert.Equal("deactivate",preview.Action);await f.Workspace.DeleteAsync("product",items,new Dictionary<Guid,string>{{p.Id,"deactivate"}});Assert.False((await f.Workspace.ProductAsync(f.Product)).Active);var d=await s.GetAsync(id);Assert.Equal(f.Product,Assert.Single(d.Products).Id);Assert.NotEmpty((await s.VersionAsync(d.LatestVersionId,true)).Data);
 });
 [PostgreSqlFact]public Task Knowledge_product_original_larger_than_10_mb_persists_with_the_new_database_limit()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var data=new byte[11*1024*1024];"%PDF-1.7"u8.CopyTo(data);var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadForProductAsync(f.Product,new(id,0,Guid.NewGuid(),"大型规格书"),"private","large.pdf",new MemoryStream(data));var d=await s.GetAsync(id);Assert.Equal(data.Length,d.Size);Assert.Equal(data,(await s.VersionAsync(d.LatestVersionId,true)).Data);Assert.Equal(f.Product,Assert.Single(d.Products).Id);
 });
 [PostgreSqlFact]public Task Knowledge_product_upload_is_atomic_idempotent_and_lists_documents_before_indexing()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=Knowledge(f);var cmd=new KnowledgeUpload(Guid.NewGuid(),0,Guid.NewGuid(),"产品规格书");
  await Task.WhenAll(s.UploadForProductAsync(f.Product,cmd,"shared","spec.txt",KnowledgeText("工作温度20℃")),s.UploadForProductAsync(f.Product,cmd,"shared","spec.txt",KnowledgeText("工作温度20℃")));
  var d=await s.GetAsync(cmd.DocumentId);Assert.Equal("shared",d.Visibility);Assert.Equal("products",d.ScopeKind);Assert.Equal(f.Product,Assert.Single(d.Products).Id);Assert.Single(await s.VersionsAsync(d.Id));Assert.Equal("queued",d.Status);
  var row=Assert.Single((await s.ProductPageAsync(f.Product,new())).Items);Assert.Equal("spec.txt",row.Filename);Assert.Null(row.ActiveRevision);Assert.Empty(await s.SearchAsync("工作温度",f.Product));Assert.NotEmpty((await s.VersionAsync(row.LatestVersionId,true)).Data);
  await Assert.ThrowsAsync<RuleViolation>(()=>s.UploadForProductAsync(f.Product,cmd,"private","spec.txt",KnowledgeText("工作温度20℃")));
  await Assert.ThrowsAsync<RuleViolation>(()=>s.UploadForProductAsync(Guid.NewGuid(),new(Guid.NewGuid(),0,Guid.NewGuid(),"错误型号"),"private","spec.txt",KnowledgeText("工作温度")));
  await Assert.ThrowsAsync<RuleViolation>(()=>s.UploadForProductAsync(f.Product,new(Guid.NewGuid(),0,Guid.NewGuid(),"错误范围"),"invalid","spec.txt",KnowledgeText("工作温度")));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
  for(var i=0;i<22;i++)await s.UploadForProductAsync(f.Product,new(Guid.NewGuid(),0,Guid.NewGuid(),"手册"+i),"private","guide-"+i+".txt",KnowledgeText("说明"));
  var first=await s.ProductPageAsync(f.Product,new(){PageSize=20});var second=await s.ProductPageAsync(f.Product,new(){Page=2,PageSize=20});Assert.Equal(23,first.Total);Assert.Equal(20,first.Items.Count);Assert.Equal(3,second.Items.Count);Assert.Empty(first.Items.Select(x=>x.Id).Intersect(second.Items.Select(x=>x.Id)));Assert.Single((await s.ProductPageAsync(f.Product,new(){Search="spec.txt"})).Items);
  Assert.Equal(23,(await s.PageAsync(new KnowledgeQuery{Scope="products",Status="processing"})).Total);Assert.Equal(0,(await s.PageAsync(new KnowledgeQuery{Status="ready"})).Total);await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();Assert.Equal(1,(await s.PageAsync(new KnowledgeQuery{Scope="products",Status="ready"})).Total);Assert.Equal(22,(await s.PageAsync(new KnowledgeQuery{Status="processing"})).Total);
 });
 [PostgreSqlFact]public Task Knowledge_product_links_versions_and_unlink_preserve_other_models_citations_and_parameters()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=Knowledge(f);var p=await f.Workspace.ProductAsync(f.Product);var other=new Product{Code="DOC-OTHER",Name="另一个型号",CategoryId=p.CategoryId};await f.Workspace.SaveProductAsync(other);
  var number=new ParameterDefinition{CategoryId=p.CategoryId,Key="CHANNELS",Label="超声通道",Kind="Number",Unit="个",Required=true,SortOrder=1};var text=new ParameterDefinition{CategoryId=p.CategoryId,Key="VOLTAGE",Label="输入电压",Kind="Text",Required=true,SortOrder=2};await f.Workspace.SaveParameterDefinitionAsync(number);await f.Workspace.SaveParameterDefinitionAsync(text);p=await f.Workspace.ProductAsync(f.Product);await f.Workspace.SaveParameterValuesAsync(p.Id,p.Version,[new(){DefinitionId=number.Id,NumberValue=2},new(){DefinitionId=text.Id,TextValue="24 V"}]);
  var id=Guid.NewGuid();await s.UploadForProductAsync(f.Product,new(id,0,Guid.NewGuid(),"产品说明书"),"shared","guide.txt",KnowledgeText("工作温度旧版20℃"));await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();var original=Assert.Single(await s.SearchAsync("工作温度",f.Product));var d=await s.GetAsync(id);
  var link=new ProductKnowledgeLink(other.Id,id,d.Version,Guid.NewGuid());await s.LinkProductAsync(link);await s.LinkProductAsync(link);d=await s.GetAsync(id);Assert.Equal(2,d.Products.Count);Assert.Single(await s.SearchAsync("工作温度",other.Id));
  await s.UploadForProductAsync(f.Product,new(id,d.Version,Guid.NewGuid(),d.Title),"private","guide-v2.txt",KnowledgeText("工作温度新版30℃"));d=await s.GetAsync(id);Assert.Equal("shared",d.Visibility);Assert.Equal(2,d.Products.Count);Assert.Equal(2,d.Revision);Assert.Equal(1,d.ActiveRevision);Assert.Equal(original.Id,Assert.Single(await s.SearchAsync("工作温度",other.Id)).Id);Assert.Contains((await s.PageAsync(new KnowledgeQuery{Status="ready"})).Items,x=>x.Id==id);
  await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();Assert.Contains("30℃",Assert.Single(await s.SearchAsync("工作温度",f.Product)).Body);Assert.Equal(original.Body,(await s.CitationAsync(original.Id)).Body);Assert.False((await s.CitationAsync(original.Id)).Current);
  var values=await f.Workspace.ParameterValuesAsync(f.Product);Assert.Equal(2,values.Single(v=>v.DefinitionId==number.Id).NumberValue);Assert.Equal("24 V",values.Single(v=>v.DefinitionId==text.Id).TextValue);
  d=await s.GetAsync(id);var unlink=new ProductKnowledgeLink(f.Product,id,d.Version,Guid.NewGuid());await s.UnlinkProductAsync(unlink);await s.UnlinkProductAsync(unlink);Assert.Empty((await s.ProductPageAsync(f.Product,new())).Items);Assert.Single((await s.ProductPageAsync(other.Id,new())).Items);Assert.Equal(original.Body,(await s.CitationAsync(original.Id)).Body);
  d=await s.GetAsync(id);await s.UnlinkProductAsync(new(other.Id,id,d.Version,Guid.NewGuid()));d=await s.GetAsync(id);Assert.Equal("unassigned",d.ScopeKind);Assert.Empty(d.Products);Assert.Equal(2,(await s.VersionsAsync(id)).Count);Assert.Empty(await s.SearchAsync("工作温度",other.Id));Assert.Single((await s.ProductPageAsync(f.Product,new(),"available")).Items);
  if(TestDatabaseRetention.Enabled&&Environment.GetEnvironmentVariable("MONOFLOW_PRODUCT_QA_DIRECTORY") is {Length:>0} output)
  {
   await s.LinkProductAsync(new(f.Product,id,d.Version,Guid.NewGuid()));var pending=Guid.NewGuid();await s.UploadForProductAsync(f.Product,new(pending,0,Guid.NewGuid(),"补充操作说明"),"private","operating.txt",KnowledgeText("操作前确认供电与超声通道配置。"));
   Directory.CreateDirectory(output);await File.WriteAllTextAsync(Path.Combine(output,"fixture.json"),JsonSerializer.Serialize(new{ConnectionString=cs,Product=f.Product,OtherProduct=other.Id,Document=id,PendingDocument=pending}));await File.WriteAllTextAsync(Path.Combine(output,"upload.txt"),"工作温度为40℃，供电为24 V。仅用于本地界面验证。");
  }
 });
 [PostgreSqlFact]public Task Knowledge_product_lists_and_mutations_preserve_visibility_owner_and_permission_boundaries()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var own=Knowledge(f);var shared=Guid.NewGuid();await own.UploadForProductAsync(f.Product,new(shared,0,Guid.NewGuid(),"共享说明书"),"shared","shared.txt",KnowledgeText("工作温度20℃"));await own.UploadForProductAsync(f.Product,new(Guid.NewGuid(),0,Guid.NewGuid(),"私有说明书"),"private","private.txt",KnowledgeText("私有参数"));var general=await IndexedKnowledge(f,"通用说明","安全操作",shared:true);
  var user=await GroupUser(f,"product-document-reader",[new("product.view",DataScope.All),new("knowledge.view",DataScope.All),new("knowledge.write",DataScope.All)]);var reader=Knowledge(f,user.Id);Assert.Equal(shared,Assert.Single((await reader.ProductPageAsync(f.Product,new())).Items).Id);Assert.Equal(general,Assert.Single((await reader.ProductPageAsync(f.Product,new(),"general")).Items).Id);Assert.Empty((await reader.ProductPageAsync(f.Product,new(),"available")).Items);var d=await own.GetAsync(shared);
  await Assert.ThrowsAsync<RuleViolation>(()=>reader.UnlinkProductAsync(new(f.Product,shared,d.Version,Guid.NewGuid())));await Assert.ThrowsAsync<RuleViolation>(()=>reader.UploadForProductAsync(f.Product,new(shared,d.Version,Guid.NewGuid(),"覆盖"),"shared","bad.txt",KnowledgeText("覆盖")));
  d=await own.GetAsync(general);await Assert.ThrowsAsync<RuleViolation>(()=>own.LinkProductAsync(new(f.Product,general,d.Version,Guid.NewGuid())));Assert.Equal("general",(await own.GetAsync(general)).ScopeKind);
  var noProduct=await GroupUser(f,"document-no-product",[new("knowledge.view",DataScope.All),new("knowledge.write",DataScope.All)]);var denied=Knowledge(f,noProduct.Id);await Assert.ThrowsAsync<RuleViolation>(()=>denied.ProductPageAsync(f.Product,new()));await Assert.ThrowsAsync<RuleViolation>(()=>denied.UploadForProductAsync(f.Product,new(Guid.NewGuid(),0,Guid.NewGuid(),"无权限"),"private","a.txt",KnowledgeText("说明")));
  d=await own.GetAsync(shared);await own.ActAsync(new(shared,d.Version,Guid.NewGuid(),"private"),"visibility");Assert.Empty((await reader.ProductPageAsync(f.Product,new())).Items);await Assert.ThrowsAsync<RuleViolation>(()=>reader.VersionAsync(d.LatestVersionId,true));
 });
}
