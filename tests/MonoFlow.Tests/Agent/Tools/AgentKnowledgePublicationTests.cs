using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Knowledge_publication_feedback_identifies_invalid_visibility_sources_and_generation_mode()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var missing=Guid.NewGuid();var checkedFeedback=0;
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("search_products",new{search="AGENT-P"})),
   _=>Task.FromResult(RepairCall("prepare_product_document",ProductDocumentArgs(f.Product,null,"正文","company"))),
   messages=>{var r=RepairReceipt(messages);Assert.Equal("invalid_arguments",r.GetProperty("status").GetString());Assert.Equal("$.visibility",r.GetProperty("path").GetString());Assert.Contains("shared",r.GetProperty("context").GetProperty("allowedValues").EnumerateArray().Select(v=>v.GetString()));Assert.Equal("correct_arguments",r.GetProperty("recovery").GetProperty("action").GetString());checkedFeedback++;return Task.FromResult(RepairCall("prepare_product_document",ProductDocumentArgs(f.Product,null,"正文",chunks:[missing])));},
   messages=>{var r=RepairReceipt(messages);Assert.Equal("$.sourceChunks[0]",r.GetProperty("path").GetString());Assert.Equal(missing,r.GetProperty("context").GetProperty("rejectedId").GetGuid());Assert.Equal("query_reference",r.GetProperty("recovery").GetProperty("action").GetString());checkedFeedback++;return Task.FromResult(RepairCall("prepare_product_document",ProductDocumentArgs(f.Product,null,"正文",sources:[missing])));},
   messages=>{Assert.Equal("$.sourceFiles[0]",RepairReceipt(messages).GetProperty("path").GetString());checkedFeedback++;return Task.FromResult(RepairCall("prepare_product_document",ProductDocumentArgs(f.Product,null,null)));},
   messages=>{Assert.Equal("$.content",RepairReceipt(messages).GetProperty("path").GetString());checkedFeedback++;return Task.FromResult(RepairCall("prepare_product_document",ProductDocumentArgs(f.Product,null,"# 已核对的产品说明","shared")));},
   _=>Task.FromResult(Final("已纠正参数并准备资料，等待确认。")));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"整理共享产品资料");var view=await agent.GetAsync(chat);
  Assert.Equal(4,checkedFeedback);Assert.Equal("ready",Assert.Single(view.Turns).State);var proposal=Assert.Single(view.Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal("shared",await f.Sql.ExecuteScalarAsync<string>("SELECT visibility FROM knowledge_documents"));
 });
 [PostgreSqlFact]public Task Parameter_update_and_generated_document_share_the_confirmed_product_version()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);var definition=new ParameterDefinition{CategoryId=p.CategoryId,Key="VOLTAGE",Label="电压",Kind="Number",Unit="V"};await f.Workspace.SaveParameterDefinitionAsync(definition);p=await f.Workspace.ProductAsync(p.Id);
  var steps=new object[]{new{key="parameters",tool="prepare_product_parameters",dependsOn=Array.Empty<string>(),arguments=new{id=p.Id,values=new[]{new{definitionId=definition.Id,numberValue=(decimal?)24,textValue=(string?)null,boolValue=(bool?)null}}}},new{key="document",tool="prepare_product_document",dependsOn=new[]{"parameters"},arguments=ProductDocumentArgs(new Dictionary<string,string>{{"$ref","parameters.id"}},null,"# 产品技术说明\n输入电压：24 V。")}};
  var s=await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("get_product",new{id=p.Id}),("prepare_operations",new{steps}));Assert.Empty(await f.Workspace.ParameterValuesAsync(p.Id));await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
  Assert.Equal(24,Assert.Single(await f.Workspace.ParameterValuesAsync(p.Id)).NumberValue);var knowledge=Knowledge(f);var doc=Assert.Single((await knowledge.ProductPageAsync(p.Id,new())).Items);var origin=JsonSerializer.Deserialize<KnowledgeOrigin>((await knowledge.VersionAsync(doc.LatestVersionId)).OriginJson)!;Assert.Equal((await f.Workspace.ProductAsync(p.Id)).Version,origin.ProductVersion);
 });
 [PostgreSqlFact]public Task New_product_and_generated_document_can_be_created_together_and_group_readers_are_rechecked()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);object Ref(string value)=>new Dictionary<string,string>{{"$ref",value}};
  var steps=new object[]{new{key="product",tool="prepare_product",dependsOn=Array.Empty<string>(),arguments=new{code="NEW-DOC-P",name="新文档产品",categoryId=product.CategoryId,unit="台",unitPrice=(decimal?)null}},new{key="document",tool="prepare_product_document",dependsOn=new[]{"product"},arguments=ProductDocumentArgs(Ref("product.id"),null,"# 新产品技术说明\n\n产品名称：新文档产品。")}};
  var s=await PrepareSequence(f,("search_products",new{search="NEW-DOC-P"}),("list_product_categories",new{}),("prepare_operations",new{steps}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals).PreviewJson)!;var doc=await new KnowledgeService(new FixedUser(f.User),f.Db).GetAsync(plan.Steps[1].ResultId);Assert.Equal(plan.Steps[0].ResultId,Assert.Single(doc.Products).Id);
  var reader=await GroupUser(f,"publication-group-reader",[new("knowledge.view",DataScope.All),new("product.view",DataScope.All)]);
  await reader.Agent.SetPreferenceAsync("direct");
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"产品资料核对",[reader.Id]));
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("prepare_product_document",ProductDocumentArgs(f.Product,null,"# 共享产品技术说明\n工作温度20℃","shared")));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(group,Guid.NewGuid(),"整理为公司共享产品说明",executorUserId:f.User);var proposal=Assert.Single((await agent.GetAsync(group)).Proposals);Assert.Single((await reader.Agent.GetAsync(group)).Proposals);
  await agent.ConfirmAsync(group,proposal.Id,proposal.Hash);Assert.Single((await reader.Agent.GetAsync(group)).Proposals);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id IN(SELECT role_id FROM user_roles WHERE user_id=@id) AND permission='knowledge.view'",new{id=reader.Id});Assert.Empty((await reader.Agent.GetAsync(group)).Proposals);
 });
 static object ProductDocumentArgs(object product,Guid? file,string? content,string visibility="private",Guid[]? sources=null,Guid[]? chunks=null)=>new{productId=product,title=file.HasValue?"产品规格原件":"产品技术说明",visibility,fileId=file,content,sourceFiles=sources??[],sourceChunks=chunks??[]};
 static async Task<(AgentService Agent,Guid Chat,Guid File,AgentProposal Proposal)> PrepareKnowledgeFiles(Fixture f,bool batch=false)
 {
  var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"规格书.txt",new MemoryStream(Encoding.UTF8.GetBytes("工作温度为20℃，请按型号核对。")));
  var steps=new object[]{new{key="import",tool="prepare_product_document",dependsOn=Array.Empty<string>(),arguments=ProductDocumentArgs(f.Product,file,null)},new{key="compose",tool="prepare_product_document",dependsOn=Array.Empty<string>(),arguments=ProductDocumentArgs(f.Product,null,"# 产品技术说明\n\n工作温度：20℃。",sources:[file])}};
  Array.Reverse(steps);
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("list_conversation_files",new{}),(batch?"prepare_operations":"prepare_product_document",batch?new{steps}:ProductDocumentArgs(f.Product,file,null)));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"将规格原件入库并整理技术说明，关联产品，仅本人可见。");var view=await agent.GetAsync(chat);
  Assert.True(view.Proposals.Count==1,brain.Feedback+" | "+Assert.Single(view.Turns).Error);return(agent,chat,file,Assert.Single(view.Proposals));
 }
 [PostgreSqlFact]public Task Conversation_original_and_generated_document_confirm_atomically_keep_sources_and_become_searchable()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await PrepareKnowledgeFiles(f,true);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(s.Proposal.PayloadJson)!;Assert.Equal(new[]{"compose","import"},plan.Steps.Select(s=>s.Proposal.Operation));
  var result=await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);Assert.Equal(result,await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));
  var knowledge=new KnowledgeService(new FixedUser(f.User),f.Db);var docs=(await knowledge.ProductPageAsync(f.Product,new())).Items;Assert.Equal(2,docs.Count);
  foreach(var doc in docs){Assert.Equal("private",doc.Visibility);Assert.Equal("queued",doc.Status);var v=await knowledge.VersionAsync(doc.LatestVersionId,true);var origin=JsonSerializer.Deserialize<KnowledgeOrigin>(v.OriginJson)!;Assert.Equal(s.Chat,origin.ConversationId);Assert.Equal(s.File,Assert.Single(origin.Sources).Id);Assert.Equal(f.Product,origin.ProductId);if(origin.Kind=="import"){Assert.Equal("规格书.txt",v.Name);Assert.Equal(await StoredFileTest.Read(f.Db,f.Sql,"conversation_files",s.File),v.Data);}else Assert.Contains("# 产品技术说明",Encoding.UTF8.GetString(v.Data));}
  Assert.Empty(await knowledge.SearchAsync("工作温度",f.Product));
  var processor=new KnowledgeProcessor(f.Db,new KnowledgeExtractor());var indexer=new KnowledgeIndexer(f.Db,new KnowledgeChunker());for(var i=0;i<2;i++){await processor.ProcessOneAsync();await indexer.ProcessOneAsync();}
  Assert.Equal(2,(await knowledge.SearchAsync("工作温度",f.Product)).Count);
  var hidden=await GroupUser(f,"publication-reader",[new("knowledge.view",DataScope.All),new("product.view",DataScope.All)]);Assert.Empty((await new KnowledgeService(new FixedUser(hidden.Id),f.Db).ProductPageAsync(f.Product,new())).Items);
  // Leave a second pending card for browser verification when explicitly retaining this fixture.
  if(TestDatabaseRetention.Enabled&&Environment.GetEnvironmentVariable("MONOFLOW_KNOWLEDGE_QA_DIRECTORY") is {Length:>0} path){var pending=await PrepareKnowledgeFiles(f,true);Directory.CreateDirectory(path);await File.WriteAllTextAsync(Path.Combine(path,"fixture.json"),JsonSerializer.Serialize(new{database=new Npgsql.NpgsqlConnectionStringBuilder(cs).Database,conversation=pending.Chat,product=f.Product,document=docs[0].Id,user=f.User}));}
 });
 [PostgreSqlFact]public Task Knowledge_publication_rechecks_source_integrity_and_rolls_back_all_outputs()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await PrepareKnowledgeFiles(f,true);await StoredFileTest.Tamper(f.Db,f.Sql,s.File);
  await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_jobs"));
 });
 [PostgreSqlFact]public Task Knowledge_publication_rejects_changed_product_and_revoked_write_permission()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await PrepareKnowledgeFiles(f);var product=await f.Workspace.ProductAsync(f.Product);product.Description="产品资料已更新";await f.Workspace.SaveProductAsync(product);
  await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
  s=await PrepareKnowledgeFiles(f);await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='knowledge.write'");await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
 });
 [PostgreSqlFact]public Task Generated_product_document_preserves_citation_and_rejects_unknown_sources()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var source=await IndexedKnowledge(f,"参考手册","工作温度为20℃",shared:true);var knowledge=new KnowledgeService(new FixedUser(f.User),f.Db);var chunk=Assert.Single(await knowledge.SearchAsync("工作温度"));
  var s=await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("search_knowledge",new{query="工作温度",productId=(Guid?)null}),("prepare_product_document",ProductDocumentArgs(f.Product,null,"# 技术说明\n工作温度20℃", "shared",chunks:[chunk.Id])));
  var id=await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);var doc=await knowledge.GetAsync(id);var v=await knowledge.VersionAsync(doc.LatestVersionId,true);var origin=JsonSerializer.Deserialize<KnowledgeOrigin>(v.OriginJson)!;Assert.Equal(chunk.Id,Assert.Single(origin.Sources).Id);Assert.Equal(chunk.Sha256,origin.Sources[0].Sha256);Assert.Equal("shared",doc.Visibility);
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("prepare_product_document",ProductDocumentArgs(f.Product,null,"正文",sources:[Guid.NewGuid()])));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"整理产品资料");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("reference_not_in_results",brain.Feedback);Assert.Contains("$.sourceFiles[0]",brain.Feedback);
  var reader=await GroupUser(f,"publication-tool-reader",[new("knowledge.view",DataScope.All),new("product.view",DataScope.All)]);Assert.DoesNotContain(AgentService.AvailableTools(await f.Db.RunAsync(db=>db.ActorAsync(reader.Id))),t=>t.Name=="prepare_product_document");
 });
}
