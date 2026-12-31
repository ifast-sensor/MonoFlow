using System.Text;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Knowledge_cleanup_protects_live_versions_rejects_stale_review_and_retains_history_identity()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var svc=Knowledge(f);var id=Guid.NewGuid();
  await svc.UploadAsync(new(id,0,Guid.NewGuid(),"历史资料"),"v1.txt",KnowledgeText("第一版资料"));var first=await svc.GetAsync(id);
  await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();
  var v1=first.LatestVersionId;first=await svc.GetAsync(id);
  await svc.UploadAsync(new(id,first.Version,Guid.NewGuid(),first.Title),"v2.txt",KnowledgeText("第二版资料"));
  var protectedPlan=await svc.PreviewCleanupAsync(id);Assert.All(protectedPlan.Items,i=>Assert.False(i.CanRemove));
  await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();
  var plan=await svc.PreviewCleanupAsync(id);Assert.True(plan.Items.Single(i=>i.Version.Id==v1).CanRemove);var d=await svc.GetAsync(id);
  await Assert.ThrowsAsync<RuleViolation>(()=>svc.CleanupAsync(new(id,plan.Version,[d.LatestVersionId],Guid.NewGuid())));
  await svc.SetVisibilityAsync(new(id,d.Version,Guid.NewGuid(),"visibility","shared"));
  await Assert.ThrowsAsync<RuleViolation>(()=>svc.CleanupAsync(new(id,plan.Version,[v1],Guid.NewGuid())));
  plan=await svc.PreviewCleanupAsync(id);var cmd=new CleanKnowledgeVersions(id,plan.Version,[v1],Guid.NewGuid());await svc.CleanupAsync(cmd);await svc.CleanupAsync(cmd);
  Assert.Single(await svc.VersionsAsync(id));await Assert.ThrowsAsync<RuleViolation>(()=>svc.VersionAsync(v1,true));
  var tombstone=await f.Db.RunAsync(db=>db.KnowledgeVersionAsync((CompanyOf(f)),v1));
  Assert.NotNull(tombstone?.CleanedAt);Assert.Equal("v1.txt",tombstone.Name);Assert.Equal("[]",tombstone.SectionsJson);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_chunks WHERE version_id=@v1",new{v1}));
  Assert.Null(await f.Sql.ExecuteScalarAsync<Guid?>("SELECT file_id FROM knowledge_versions WHERE id=@v1",new{v1}));
  var reader=await GroupUser(f,"cleanup-reader",[new("knowledge.view",DataScope.All),new("knowledge.write",DataScope.All),new("knowledge.remove",DataScope.All)]);
  await Assert.ThrowsAsync<RuleViolation>(()=>Knowledge(f,reader.Id).PreviewCleanupAsync(id));
  d=await svc.GetAsync(id);await svc.UploadAsync(new(id,d.Version,Guid.NewGuid(),d.Title),"v3.txt",KnowledgeText("第三版资料"));Assert.Equal(3,(await svc.GetAsync(id)).Revision);
 });
 static Guid CompanyOf(Fixture f)=>f.Sql.ExecuteScalar<Guid>("SELECT company_id FROM users WHERE id=@id",new{id=f.User});
 [PostgreSqlFact]public Task Contract_cleanup_rechecks_permissions_preserves_current_original_and_removes_only_obsolete_files()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var contracts=new ContractService(new FixedUser(f.User),f.Db);var input=new ContractArchiveInput{CustomerId=f.Customer,Title="归档资料"};await contracts.ArchiveAsync(input,Guid.NewGuid(),"原件.pdf",ArchivePdf());var c=await contracts.GetAsync(input.Id);var svc=new AttachmentService(new FixedUser(f.User),f.Db);
  var original=Assert.Single(await svc.ListAsync(new("contract",c.Id)));var old=await svc.UploadAsync(new(new("contract",c.Id),c.Version,Guid.NewGuid(),"其他","旧补充资料",true,true),"old.pdf",new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7 obsolete")));
  // Existing removed records are retained today; cleanup must release their stored-file references.
  await f.Sql.ExecuteAsync("UPDATE document_attachments SET removed_at=now(),removed_by=@by,removal_reason='重复文件' WHERE id=@old",new{by=f.User,old});
  var plan=await svc.PreviewContractCleanupAsync(c.Id);Assert.False(plan.Items.Single(i=>i.File.Id==original.Id).CanRemove);Assert.True(plan.Items.Single(i=>i.File.Id==old).CanRemove);
  await Assert.ThrowsAsync<RuleViolation>(()=>svc.CleanupContractAsync(new(c.Id,plan.Version,[original.Id],Guid.NewGuid())));
  var cmd=new CleanContractAttachments(c.Id,plan.Version,[old],Guid.NewGuid());await svc.CleanupContractAsync(cmd);await svc.CleanupContractAsync(cmd);
  Assert.Single(await svc.ListAsync(new("contract",c.Id)));await Assert.ThrowsAsync<RuleViolation>(()=>svc.DownloadAsync(old));
  var tombstone=await f.Db.RunAsync(db=>db.DeletedDocumentSourceAsync(CompanyOf(f),"attachment",old));Assert.NotNull(tombstone);Assert.Equal(c.Id,tombstone.Id);
  Assert.NotEmpty((await svc.DownloadAsync(original.Id)).Data);
 });
 [PostgreSqlFact]public Task Knowledge_cleanup_keeps_customer_publication_and_authorized_historical_answers()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"可清理的历史资料","工作温度20℃",shared:true);var svc=Knowledge(f);var d=await svc.GetAsync(id);var old=d.LatestVersionId;
  await svc.SetVisibilityAsync(new(id,d.Version,Guid.NewGuid(),"visibility","customer"));d=await svc.GetAsync(id);await svc.PublishAsync(new(id,d.Version,Guid.NewGuid(),"publish","customer",old));
  var brain=new OperationSequenceBrain(("search_knowledge",new{query="工作温度",productId=(Guid?)null}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查询工作温度");var before=await agent.GetAsync(chat);var answer=before.Turns.Single().Answer;var reference=Assert.Single(before.Knowledge);
  d=await svc.GetAsync(id);await svc.UploadAsync(new(id,d.Version,Guid.NewGuid(),d.Title),"new.txt",KnowledgeText("新版工作温度25℃"));await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();
  Assert.Equal("当前客户发布版本",(await svc.PreviewCleanupAsync(id)).Items.Single(i=>i.Version.Id==old).RetainReason);
  d=await svc.GetAsync(id);await svc.WithdrawAsync(new(id,d.Version,Guid.NewGuid(),"withdraw"));var plan=await svc.PreviewCleanupAsync(id);await svc.CleanupAsync(new(id,plan.Version,[old],Guid.NewGuid()));
  var turn=Assert.Single((await agent.GetAsync(chat)).Turns);Assert.False(turn.ContentRestricted);Assert.Equal(answer,turn.Answer);Assert.Contains("knowledge/"+reference.ChunkId,turn.UnavailableSources);
 });
 [PostgreSqlFact]public Task Contract_cleanup_preserves_old_approval_and_signed_evidence_but_releases_unused_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var setup=await ContractUpdateSetup(f);var contracts=new ContractService(new FixedUser(f.User),f.Db);var svc=new AttachmentService(new FixedUser(f.User),f.Db);var c=await contracts.GetAsync(setup.Contract.Id);
  async Task<Guid> Upload(string category,string name){c=await contracts.GetAsync(c.Id);return await svc.UploadAsync(new(new("contract",c.Id),c.Version,Guid.NewGuid(),category,"",true,true),name,ArchivePdf());}
  var body=await Upload("合同正文","body.pdf");var unused=await Upload("其他","unused.pdf");c=await contracts.GetAsync(c.Id);await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid(),FileId:body),"approve");
  var signed=await Upload("签署件","signed.pdf");c=await contracts.GetAsync(c.Id);await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid(),SignedDate:BusinessDate.Today,FileId:signed),"sign");c=await contracts.GetAsync(c.Id);await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()),"revise");
  var plan=await svc.PreviewContractCleanupAsync(c.Id);Assert.False(plan.Items.Single(i=>i.File.Id==body).CanRemove);Assert.False(plan.Items.Single(i=>i.File.Id==signed).CanRemove);Assert.True(plan.Items.Single(i=>i.File.Id==unused).CanRemove);
  await Assert.ThrowsAsync<RuleViolation>(()=>svc.CleanupContractAsync(new(c.Id,plan.Version,[signed,unused],Guid.NewGuid())));Assert.NotEmpty((await svc.DownloadAsync(unused)).Data);
  await svc.CleanupContractAsync(new(c.Id,plan.Version,[unused],Guid.NewGuid()));Assert.NotEmpty((await svc.DownloadAsync(body)).Data);Assert.NotEmpty((await svc.DownloadAsync(signed)).Data);Assert.Equal(2,(await contracts.RevisionsAsync(c.Id)).Count);
 });
 [PostgreSqlFact]public Task Knowledge_cleanup_preserves_originals_used_by_corrections()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"校对依据","工作温度20℃");var svc=Knowledge(f);var corrections=new KnowledgeCorrectionService(new FixedUser(f.User),f.Db);var correction=await corrections.GetPageAsync(id);
  await corrections.SavePageAsync(new(id,correction.SourceVersionId,correction.Revision,Guid.NewGuid(),"核对原文",correction.Sections));var d=await svc.GetAsync(id);
  await svc.UploadAsync(new(id,d.Version,Guid.NewGuid(),d.Title),"next.txt",KnowledgeText("新版温度25℃"));await new KnowledgeProcessor(f.Db,new KnowledgeExtractor()).ProcessOneAsync();await new KnowledgeIndexer(f.Db,new KnowledgeChunker()).ProcessOneAsync();
  var plan=await svc.PreviewCleanupAsync(id);Assert.Equal("校对记录仍在引用",plan.Items.Single(i=>i.Version.Id==correction.SourceVersionId).RetainReason);
  await Assert.ThrowsAsync<RuleViolation>(()=>svc.CleanupAsync(new(id,plan.Version,[correction.SourceVersionId],Guid.NewGuid())));Assert.NotEmpty((await svc.VersionAsync(correction.SourceVersionId,true)).Data);
 });
}
