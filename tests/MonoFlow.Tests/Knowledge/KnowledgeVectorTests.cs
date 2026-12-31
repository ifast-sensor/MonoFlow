using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 sealed class VectorFake:IKnowledgeEmbedding
 {
  public EmbeddingProfile Profile{get;}=new("test-vector-512","test-model","test-tokenizer","test-pipeline");public EmbeddingRuntimeState State=>new("ready",Profile.Id,512,"");public bool Fail;public Func<Task>? During;public int Calls;
  public async Task<float[]> EncodeAsync(string text,bool query,CancellationToken token=default){Calls++;if(During is not null){var f=During;During=null;await f();}if(Fail)throw new InvalidOperationException("provider-secret");return Axis(query||text.Contains("目标")?0:1);}
 }
 static float[] Axis(int index){var v=new float[512];v[index]=1;return v;}
 static async Task IndexVectors(Fixture f,VectorFake model){var w=new KnowledgeVectorWorker(f.Db,model);for(var i=0;i<30&&await w.ProcessOneAsync();i++){} }
 [PostgreSqlFact]public Task Knowledge_vectors_recall_without_literal_match_and_report_partial_and_fallback()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var model=new VectorFake();await IndexedKnowledge(f,"目标型号说明","目标：允许低温使用，最低零下二十度。","products",[f.Product],true);var service=new KnowledgeService(new FixedUser(f.User),f.Db,model);
  Assert.Empty((await service.SearchResultAsync("寒冷环境",f.Product)).Items);await IndexVectors(f,model);var result=await service.SearchResultAsync("寒冷环境",f.Product);Assert.Equal("hybrid",result.Mode);Assert.Contains("目标",Assert.Single(result.Items).Body);
  var mismatched=await f.Db.RunAsync(async db=>await db.HybridKnowledgeAsync(await db.ActorAsync(f.User),[f.User],["目标"],f.Product,new(model.Profile with{Pipeline="incompatible"},Axis(0))));Assert.Equal("keyword_only",mismatched.Mode);
  await IndexedKnowledge(f,"后续资料","其他说明",shared:true);Assert.Equal("hybrid_partial",(await service.SearchResultAsync("寒冷环境",f.Product)).Mode);model.Fail=true;Assert.Equal("keyword_only",(await service.SearchResultAsync("目标",f.Product)).Mode);Assert.Single((await service.SearchResultAsync("目标",f.Product)).Items);
 });
 [PostgreSqlFact]public Task Knowledge_vectors_filter_private_other_models_and_revoked_sharing_before_ranking()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var reader=await GroupUser(f,"vector-reader",[new("knowledge.view",DataScope.All),new("product.view",DataScope.All)]);var model=new VectorFake();var id=await IndexedKnowledge(f,"共享型号","目标公开资料","products",[f.Product],true);await IndexedKnowledge(f,"私有","目标秘密",shared:false);await IndexedKnowledge(f,"未归类","目标未归类","unassigned",shared:true);var p=await f.Workspace.ProductAsync(f.Product);var other=new Product{Code="OTHER",Name="其他",CategoryId=p.CategoryId};await f.Workspace.SaveProductAsync(other);await IndexedKnowledge(f,"其他型号","目标其他","products",[other.Id],true);await IndexVectors(f,model);var s=new KnowledgeService(new FixedUser(reader.Id),f.Db,model);
  var hits=(await s.SearchResultAsync("语义问题",f.Product)).Items;Assert.Equal(id,Assert.Single(hits).DocumentId);
  model.During=async()=>{var d=await Knowledge(f).GetAsync(id);await Knowledge(f).ActAsync(new(id,d.Version,Guid.NewGuid(),"private"),"visibility");};Assert.Empty((await s.SearchResultAsync("语义问题",f.Product)).Items);await Assert.ThrowsAsync<RuleViolation>(()=>s.CitationAsync(hits[0].Id));
 });
 [PostgreSqlFact]public Task Knowledge_vector_preflight_and_post_inference_recheck_role_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await IndexedKnowledge(f,"说明","目标资料",shared:true);var user=await GroupUser(f,"vector-removed",[new("knowledge.view",DataScope.All)]);var model=new VectorFake();await IndexVectors(f,model);var s=new KnowledgeService(new FixedUser(user.Id),f.Db,model);
  model.During=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id IN (SELECT role_id FROM user_roles WHERE user_id=@id) AND permission='knowledge.view'",new{id=user.Id});await Assert.ThrowsAsync<RuleViolation>(()=>s.SearchResultAsync("语义查询"));var calls=model.Calls;await Assert.ThrowsAsync<RuleViolation>(()=>s.SearchResultAsync("语义查询"));Assert.Equal(calls,model.Calls);
 });
 [PostgreSqlFact]public Task Knowledge_vector_stale_leases_versions_and_removed_sources_cannot_publish()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"旧说明","目标旧内容");var model=new VectorFake();var j=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeEmbeddingAsync(model.Profile)))!;await f.Sql.ExecuteAsync("UPDATE knowledge_embedding_jobs SET lease_until=now()-interval '1 second'");var j2=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeEmbeddingAsync(model.Profile)))!;Assert.False(await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeEmbeddingAsync(j,Axis(0),"")));
  var s=Knowledge(f);var d=await s.GetAsync(id);await s.UploadAsync(new(id,d.Version,Guid.NewGuid(),d.Title),"new.txt",KnowledgeText("目标新内容"));await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();Assert.False(await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeEmbeddingAsync(j2,Axis(0),"")));var j3=(await f.Db.RunBusinessAsync(db=>db.ClaimKnowledgeEmbeddingAsync(model.Profile)))!;d=await s.GetAsync(id);await s.ActAsync(new(id,d.Version,Guid.NewGuid(),"不再使用"),"remove");Assert.False(await f.Db.RunBusinessAsync(db=>db.FinishKnowledgeEmbeddingAsync(j3,Axis(0),"")));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_embeddings"));
 });
 [PostgreSqlFact]public Task Knowledge_vector_profile_integrity_failure_retry_and_group_sources_use_existing_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var model=new VectorFake();await IndexedKnowledge(f,"共享","目标工作温度20℃",shared:true);var privateId=await IndexedKnowledge(f,"私有","目标工作温度999℃");await IndexVectors(f,model);await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunBusinessAsync(async db=>{await db.EnsureEmbeddingProfileAsync(model.Profile with{ModelHash="different"});return true;}));
  var guest=await GroupUser(f,"vector-group",[new("knowledge.view",DataScope.All),new("product.view",DataScope.All)]);await guest.Agent.SetPreferenceAsync("direct");var brain=new KnowledgeSearchBrain(f.Product);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),model);var c=await agent.CreateGroupAsync(new(Guid.NewGuid(),"向量讨论",[guest.Id]));await agent.SendAsync(c,Guid.NewGuid(),"工作温度");Assert.Contains("hybrid",brain.Result);Assert.DoesNotContain(privateId.ToString(),brain.Result);Assert.Single((await guest.Agent.GetAsync(c)).Knowledge);
  await IndexedKnowledge(f,"失败","目标第三份资料");model.Fail=true;await new KnowledgeVectorWorker(f.Db,model).ProcessOneAsync();var service=new KnowledgeService(new FixedUser(f.User),f.Db,model);Assert.Equal(1,(await service.EmbeddingStatusAsync()).Coverage.Failed);await service.RetryEmbeddingAsync();model.Fail=false;await IndexVectors(f,model);Assert.Equal(0,(await service.EmbeddingStatusAsync()).Coverage.Failed);Assert.Equal(3,(await service.EmbeddingStatusAsync()).Coverage.Ready);
 });
 [Fact]public async Task Knowledge_vector_fallback_does_not_expose_provider_details_and_rejects_bad_vectors()
 {var fake=new VectorFake{Fail=true};Assert.Null(await KnowledgeVectors.TryQueryAsync(fake,"查询"));Assert.Throws<RuleViolation>(()=>KnowledgeVectors.Validate(new float[512]));Assert.Throws<RuleViolation>(()=>KnowledgeVectors.Validate([float.NaN]));var local=new LocalKnowledgeEmbedding(null);Assert.Null(await KnowledgeVectors.TryQueryAsync(local,"查询"));Assert.Equal("not_configured",local.State.State);}
}
