using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<Guid> IndexedKnowledge(Fixture f,string title,string text,string scope="general",Guid[]? products=null,bool shared=false)
 {var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadAsync(new(id,0,Guid.NewGuid(),title),title+".txt",KnowledgeText(text));var d=await s.GetAsync(id);await s.SetScopeAsync(new(id,d.Version,Guid.NewGuid(),scope,products??[]));d=await s.GetAsync(id);if(shared)await s.ActAsync(new(id,d.Version,Guid.NewGuid(),"shared"),"visibility");await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();return id;}
 [Fact]public void Knowledge_chunks_enforce_real_token_budget_overlap_unicode_and_context()
 {
  var text=string.Concat(Enumerable.Repeat("型号甲工作温度二十摄氏度😀，Operating condition is normal.\n",150));var chunks=new KnowledgeChunker().Split([new("段落 3",text,"型号甲 · 操作说明")]);Assert.True(chunks.Count>1);Assert.All(chunks,c=>{Assert.InRange(KnowledgeChunker.Count(c.Body),1,700);Assert.Equal(c.TokenCount,KnowledgeChunker.Count(c.Body));Assert.StartsWith("型号甲",c.Body);Assert.DoesNotContain("\uFFFD",c.Body);Assert.Contains("段落 3",c.Location);Assert.Equal(64,c.Sha256.Length);});Assert.Throws<RuleViolation>(()=>new KnowledgeChunker().Split([new("表头",text,new string('中',1000))]));
 }
 [PostgreSqlFact]public Task Knowledge_search_product_general_unassigned_and_permissions_filter_before_limit()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var own=Knowledge(f);var user=await GroupUser(f,"search-reader",[new("knowledge.view",DataScope.All),new("product.view",DataScope.All)]);var reader=Knowledge(f,user.Id);
  var model=await IndexedKnowledge(f,"型号资料","型号甲工作温度为20℃","products",[f.Product],true);var general=await IndexedKnowledge(f,"通用资料","工作温度应先核对型号",shared:true);await IndexedKnowledge(f,"私有资料","工作温度私有信息");await IndexedKnowledge(f,"待归类","工作温度未核对","unassigned",shared:true);var p=await f.Workspace.ProductAsync(f.Product);var other=new Product{Code="OTHER",Name="其他型号",CategoryId=p.CategoryId};await f.Workspace.SaveProductAsync(other);await IndexedKnowledge(f,"其他型号资料","工作温度为80℃","products",[other.Id],true);
  var hits=await reader.SearchAsync("工作温度",f.Product);Assert.Equal(2,hits.Count);Assert.Contains(hits,h=>h.DocumentId==model);Assert.Contains(hits,h=>h.DocumentId==general);Assert.DoesNotContain(hits,h=>h.Body.Contains("80℃")||h.Body.Contains("私有"));Assert.Equal(4,(await reader.SearchAsync("工作温度")).Count);Assert.Empty(await reader.SearchAsync("工作%"));Assert.Empty(await reader.SearchAsync("工作_"));Assert.Empty(await reader.SearchAsync("工作温度 不存在"));
  var d=await own.GetAsync(model);await own.ActAsync(new(model,d.Version,Guid.NewGuid(),"private"),"visibility");await Assert.ThrowsAsync<RuleViolation>(()=>reader.CitationAsync(hits.Single(h=>h.DocumentId==model).Id));Assert.Single(await reader.SearchAsync("工作温度",f.Product));
 });
 // 资料名本身也是检索入口：标题命中返回首块，不再只能靠正文关键词。
 [PostgreSqlFact]public Task Shared_document_is_searchable_by_title_from_another_user()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var doc=await IndexedKnowledge(f,"笔记本外购资料","笔记本电脑外部采购清单：型号 A，数量 2。",shared:true);
  var reader=await GroupUser(f,"title-only-reader",[new("knowledge.view",DataScope.All)]);
  var library=await Knowledge(f,reader.Id).PageAsync(new(){Search="笔记本外购资料"});
  Assert.Contains(library.Items,d=>d.Id==doc);
  Assert.Equal(doc,Assert.Single(await Knowledge(f,reader.Id).SearchAsync("笔记本外购资料")).DocumentId);
  Assert.Single(await Knowledge(f,reader.Id).SearchAsync("笔记本"));
 });
 // 上传后尚未提取/索引的版本仍会出现在资料库，但检索按 active_version_id 过滤，看不到它。
 [PostgreSqlFact]public Task Uploaded_but_unindexed_document_is_listed_yet_not_searchable()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadAsync(new(id,0,Guid.NewGuid(),"笔记本外购资料"),"笔记本外购资料.txt",KnowledgeText("笔记本电脑外部采购清单：型号 A，数量 2。"));
  var d=await s.GetAsync(id);await s.ActAsync(new(id,d.Version,Guid.NewGuid(),"shared"),"visibility");
  var library=await s.PageAsync(new(){Search="笔记本外购资料"});
  Assert.Contains(library.Items,x=>x.Id==id);
  Assert.Empty(await s.SearchAsync("笔记本"));
 });
 // 0 命中必须说明差在哪：可见但未索引、还是关键词/型号范围需要调整。
 [PostgreSqlFact]public Task Knowledge_zero_hits_explain_unindexed_visibility_and_keyword_rules()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadAsync(new(id,0,Guid.NewGuid(),"笔记本外购资料"),"笔记本外购资料.txt",KnowledgeText("笔记本电脑外部采购清单：型号 A，数量 2。"));var d=await s.GetAsync(id);await s.ActAsync(new(id,d.Version,Guid.NewGuid(),"shared"),"visibility");
  var reader=await GroupUser(f,"zero-hit-reader",[new("knowledge.view",DataScope.All)]);
  var brain=new ReplyCheckBrain([FluencyCall("search_tools",new{query="search_knowledge",limit=1}),FluencyCall("search_knowledge",new{query="笔记本",productId=(Guid?)null}),Final("这份资料还没完成检索索引，暂时查不到正文。")]);
  var agent=new AgentService(new FixedUser(reader.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查笔记本外购资料");
  var receipt=JsonSerializer.Deserialize<JsonElement>(Content(brain.Requests[2][^1]));
  Assert.True(receipt.TryGetProperty("matchedChunkCount",out var count),receipt.GetRawText());Assert.Equal(0,count.GetInt32());
  Assert.Equal(1,receipt.GetProperty("diagnostics").GetProperty("visibleDocuments").GetInt32());
  Assert.Equal(1,receipt.GetProperty("diagnostics").GetProperty("unsearchableDocuments").GetInt32());
  Assert.Contains(receipt.GetProperty("hints").EnumerateArray(),h=>h.GetString()!.Contains("尚未完成检索索引"));
 });
 [PostgreSqlFact]public Task Knowledge_index_publish_is_atomic_old_version_serves_until_success_and_citations_are_immutable()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=Knowledge(f);var id=await IndexedKnowledge(f,"手册","工作温度旧版20℃");var first=Assert.Single(await s.SearchAsync("工作温度"));var d=await s.GetAsync(id);await s.UploadAsync(new(id,d.Version,Guid.NewGuid(),d.Title),"new.txt",KnowledgeText("工作温度新版30℃"));Assert.Equal(first.Id,Assert.Single(await s.SearchAsync("工作温度")).Id);await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();var j=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeIndexAsync()))!;Assert.Null(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeIndexAsync()));d=await s.GetAsync(id);Assert.Equal(first.VersionId,d.ActiveVersionId);await s.ActAsync(new(id,d.Version,Guid.NewGuid()),"cancel");Assert.False(await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeIndexAsync(j,new KnowledgeChunker().Split([new("L1","不应发布")]),"")));Assert.Equal(first.Id,Assert.Single(await s.SearchAsync("工作温度")).Id);
  d=await s.GetAsync(id);await s.ActAsync(new(id,d.Version,Guid.NewGuid()),"index-retry");await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();var latest=Assert.Single(await s.SearchAsync("工作温度"));Assert.NotEqual(first.Id,latest.Id);Assert.Contains("30℃",latest.Body);Assert.False((await s.CitationAsync(first.Id)).Current);Assert.Equal(first.Body,(await s.CitationAsync(first.Id)).Body);Assert.Equal(first.Sha256,(await s.CitationAsync(first.Id)).Sha256);Assert.True((await s.CitationAsync(latest.Id)).Current);Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("select count(*) from knowledge_chunks"));
 });
 [PostgreSqlFact]public Task Knowledge_index_expired_leases_new_uploads_and_removal_cannot_publish_old_results()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=Knowledge(f);var id=Guid.NewGuid();await s.UploadAsync(new(id,0,Guid.NewGuid(),"租约"),"a.txt",KnowledgeText("工作温度"));await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();var a=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeIndexAsync()))!;await f.Sql.ExecuteAsync("UPDATE knowledge_index_jobs SET lease_until=now()-interval '1 second'");var b=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeIndexAsync()))!;var chunks=new KnowledgeChunker().Split([new("L1","工作温度")]);Assert.NotEqual(a.Lease,b.Lease);Assert.False(await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeIndexAsync(a,chunks,"")));var d=await s.GetAsync(id);await s.UploadAsync(new(id,d.Version,Guid.NewGuid(),d.Title),"b.txt",KnowledgeText("新工作温度"));Assert.False(await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeIndexAsync(b,chunks,"")));await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();var c=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeIndexAsync()))!;d=await s.GetAsync(id);await s.ActAsync(new(id,d.Version,Guid.NewGuid(),"移除原因"),"remove");Assert.False(await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeIndexAsync(c,chunks,"")));Assert.Empty(await s.SearchAsync("工作温度"));
 });
 [PostgreSqlFact]public Task Knowledge_agent_search_uses_guarded_product_and_revokes_history_and_citations()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"规格书","型号甲工作温度为20℃","products",[f.Product],true);var user=await GroupUser(f,"knowledge-agent",[new("knowledge.view",DataScope.All),new("product.view",DataScope.All)]);var brain=new KnowledgeSearchBrain(f.Product);var agent=new AgentService(new FixedUser(user.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"型号的工作温度是多少");var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Single(view.Knowledge);Assert.Contains("keyword_only",brain.Result);Assert.Contains("20",brain.Result);Assert.Empty(view.Proposals);var reference=view.Knowledge.Single();Assert.Equal(reference,Assert.Single(view.Events.SelectMany(e=>e.Knowledge)));Assert.Equal(view.Turns.Single().Id,Assert.Single(view.Events,e=>e.Knowledge.Count>0).TurnId);Assert.Equal(reference.Sha256,(await Knowledge(f,user.Id).CitationAsync(reference.ChunkId)).Sha256);
  var d=await Knowledge(f).GetAsync(id);await Knowledge(f).ActAsync(new(id,d.Version,Guid.NewGuid(),"private"),"visibility");Assert.All((await agent.GetAsync(chat)).Turns,t=>{Assert.True(t.ContentRestricted);Assert.Empty(t.Answer);});Assert.Empty((await agent.GetAsync(chat)).Events);await Assert.ThrowsAsync<RuleViolation>(()=>Knowledge(f,user.Id).CitationAsync(reference.ChunkId));
  brain.SkipProducts=true;chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"猜测型号");Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Single().State);Assert.Contains("blocked",brain.Result);Assert.Empty((await agent.GetAsync(chat)).Knowledge);
 });
 [PostgreSqlFact]public Task Knowledge_agent_group_search_never_exposes_private_source_and_masks_revoked_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await IndexedKnowledge(f,"秘密私有资料","工作温度机密参数999");var shared=await IndexedKnowledge(f,"通用公开资料","工作温度共享20℃",shared:true);var guest=await GroupUser(f,"knowledge-group",[new("knowledge.view",DataScope.All),new("product.view",DataScope.All)]);await guest.Agent.SetPreferenceAsync("direct");var brain=new KnowledgeSearchBrain(f.Product);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"资料讨论",[guest.Id]));await agent.SendAsync(chat,Guid.NewGuid(),"工作温度");var view=await guest.Agent.GetAsync(chat);Assert.Single(view.Knowledge);Assert.DoesNotContain("999",brain.Result);Assert.DoesNotContain("秘密",brain.Result);var d=await Knowledge(f).GetAsync(shared);await Knowledge(f).ActAsync(new(shared,d.Version,Guid.NewGuid(),"private"),"visibility");view=await guest.Agent.GetAsync(chat);Assert.Empty(view.Knowledge);Assert.Empty(view.Events);Assert.All(view.Turns,t=>Assert.Equal("",t.Answer));
 });
 // The authorization pre-check and the query share one parse, so an empty UUID reports the same field
 // path whether or not a vector model is attached, and only JSON null widens the range.
 [PostgreSqlFact]public Task An_empty_knowledge_product_id_reports_its_field_path_and_null_keeps_the_visible_range()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await IndexedKnowledge(f,"检索手册","工作温度20℃",shared:true);
  foreach(var embedding in new IKnowledgeEmbedding?[]{null,new ConcurrentEmbedding()}){
   var brain=new CallbackRepairBrain(
    _=>Task.FromResult(RepairCall("search_knowledge",new{query="工作温度",productId=""})),
    messages=>{
     var failure=RepairReceipt(messages);
     Assert.Equal("invalid_arguments",failure.GetProperty("status").GetString());Assert.Equal("$.productId",failure.GetProperty("path").GetString());
     Assert.Equal("\"\"",failure.GetProperty("actual").GetString());Assert.Contains("JSON null",failure.GetProperty("expected").GetString());Assert.False(failure.GetProperty("businessSaved").GetBoolean());
     return embedding is null?Task.FromResult(RepairCall("search_knowledge",new{query="工作温度",productId=(string?)null})):Task.FromResult(Final("参数已按字段路径纠正。"));
    },
    messages=>{var ok=RepairReceipt(messages);Assert.False(ok.TryGetProperty("status",out var status)&&status.GetString()=="invalid_arguments");Assert.Equal("all_authorized_documents",ok.GetProperty("scope").GetString());return Task.FromResult(Final("已按当前可见资料检索。"));});
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),embedding);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查资料");
   var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Empty(view.Proposals);
  }
 });
 sealed class KnowledgeSearchBrain(Guid product):IAgentModel
 {
  public bool SkipProducts;public string Result="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {var list=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(list,m=>m.GetProperty("role").GetString()=="user");var replies=list.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();AgentModelReply Call(string name,object args)=>new("",new("knowledge-"+replies.Length,name,JsonSerializer.Serialize(args)));if(replies.Length==0&&!SkipProducts)return Task.FromResult(Call("search_products",new{search="AGENT-P"}));if(replies.Length<(SkipProducts?1:2))return Task.FromResult(Call("search_knowledge",new{query="工作温度",productId=(Guid?)product}));Result=replies.Last().GetProperty("content").GetString()!;return Task.FromResult(new AgentModelReply("资料原文：工作温度20℃。请核对下方引用的规格书版本和原文位置；当前仅关键词检索。"));}
 }
}
