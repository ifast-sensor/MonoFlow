using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [Fact]
 public void Artifact_import_tool_requires_enabled_artifacts_and_existing_knowledge_grants()
 {
  Actor Actor(params string[] grants)=>new(Guid.NewGuid(),Guid.NewGuid(),"reader",true,grants.Select(g=>new Grant(g,DataScope.All)).ToArray());
  foreach(var actor in new[]{Actor(),Actor("knowledge.view"),Actor("knowledge.write")})
   Assert.DoesNotContain(AgentService.AvailableTools(actor,artifacts:true),t=>t.Name=="prepare_artifact_knowledge");
  var writer=Actor("knowledge.view","knowledge.write");
  Assert.DoesNotContain(AgentService.AvailableTools(writer with{CustomerId=Guid.NewGuid()},artifacts:true),t=>t.Name=="prepare_artifact_knowledge");
  Assert.DoesNotContain(AgentService.AvailableTools(writer),t=>t.Name=="prepare_artifact_knowledge");
  var tool=Assert.Single(AgentService.AvailableTools(writer,artifacts:true),t=>t.Name=="prepare_artifact_knowledge");
  Assert.Equal(AgentToolEffect.Prepare,tool.Effect);Assert.True(tool.InternalAudience);
  Assert.Equal(new[]{"pdf","docx","xlsx"},tool.Schema.GetProperty("properties").GetProperty("format").GetProperty("enum").EnumerateArray().Where(v=>v.ValueKind!=JsonValueKind.Null).Select(v=>v.GetString()));
 }

 [PostgreSqlFact]
 public Task Artifact_import_confirms_exact_bytes_once_and_copy_survives_conversation_cleanup()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await GeneratedArtifact(f);
  var source=(await s.Service.DownloadAsync(s.Id,"docx")).Data;
  var prepared=await PrepareArtifactImport(f,s.Chat,s.Id);
  await using(var cleanupGate=await f.Sql.BeginTransactionAsync())
  {
   await f.Sql.ExecuteAsync("SELECT pg_advisory_xact_lock(723628152)",transaction:cleanupGate);
   var history=await prepared.Agent.GetAsync(s.Chat).WaitAsync(TimeSpan.FromSeconds(2));
   Assert.Contains(history.Proposals,p=>p.Id==prepared.Proposal.Id&&p.State=="pending");
   await cleanupGate.RollbackAsync();
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
  var id=await prepared.Agent.ConfirmAsync(s.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);
  Assert.Equal(id,await prepared.Agent.ConfirmAsync(s.Chat,prepared.Proposal.Id,prepared.Proposal.Hash));
  var knowledge=new KnowledgeService(new FixedUser(f.User),f.Db);var doc=await knowledge.GetAsync(id);
  var version=await knowledge.VersionAsync(doc.LatestVersionId,true);
  Assert.Equal(source,version.Data);Assert.Equal("queued",doc.Status);Assert.Equal("private",doc.Visibility);
  var copy=await f.Sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM knowledge_versions WHERE id=@id",new{id=version.Id});
  Assert.NotEqual(s.File.FileId,copy);
  var origin=JsonSerializer.Deserialize<KnowledgeOrigin>(version.OriginJson)!;
  Assert.Equal("artifact",origin.Kind);Assert.Equal(s.Id,Assert.Single(origin.Sources).Id);
  // Make the source bytes old: deletion must start a new grace period, not use creation age.
  File.SetLastWriteTimeUtc(f.Db.Files.PathFor(s.File.FileId),DateTime.UtcNow.AddDays(-3));
  await f.Agent.DeleteAsync(s.Chat);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_artifacts"));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_artifact_files"));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT cleanup_after>now()+interval '23 hours' FROM stored_files WHERE id=@FileId",s.File));
  var cleanup=new FileCleanupService(f.Db);await cleanup.CleanUnreferencedAsync();
  Assert.True(File.Exists(f.Db.Files.PathFor(s.File.FileId)));
  await f.Sql.ExecuteAsync("UPDATE stored_files SET cleanup_after=now()-interval '1 second' WHERE id=@FileId",s.File);
  await cleanup.CleanUnreferencedAsync();Assert.False(File.Exists(f.Db.Files.PathFor(s.File.FileId)));
  Assert.Equal(source,(await knowledge.VersionAsync(version.Id,true)).Data);
 });

 [PostgreSqlFact]
 public Task Artifact_import_rejects_replaced_file_and_revoked_permission_and_other_conversations()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await GeneratedArtifact(f);var prepared=await PrepareArtifactImport(f,s.Chat,s.Id);
  await f.Db.RunAsync(async db=>{var a=await db.ActorAsync(f.User);var artifact=(await db.ArtifactAsync(a.CompanyId,s.Id))!;var bytes=(await db.ArtifactFileAsync(a.CompanyId,s.Id,"docx"))!.Data;await db.SaveArtifactFileAsync(a,artifact,"docx",bytes,Convert.ToHexString(SHA256.HashData(bytes)),new string('B',64));return true;});
  await Assert.ThrowsAsync<RuleViolation>(()=>prepared.Agent.ConfirmAsync(s.Chat,prepared.Proposal.Id,prepared.Proposal.Hash));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
  var another=await f.Agent.CreateAsync();var actor=await f.Workspace.MeAsync();
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunAsync(db=>AgentArtifactService.KnowledgeImportSourceAsync(db,actor,another,s.Id,"docx")));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunAsync(db=>AgentArtifactService.KnowledgeImportSourceAsync(db,actor,s.Chat,s.Id,"html")));
  // A fresh proposal still rechecks the confirming user's write permission.
  prepared=await PrepareArtifactImport(f,s.Chat,s.Id);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='knowledge.write'");
  await Assert.ThrowsAsync<RuleViolation>(()=>prepared.Agent.ConfirmAsync(s.Chat,prepared.Proposal.Id,prepared.Proposal.Hash));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
 });

 [PostgreSqlFact]
 public Task Artifact_import_reuses_batch_confirmation_and_product_association()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await GeneratedArtifact(f);
  var steps=new[]{new{key="import",tool="prepare_artifact_knowledge",dependsOn=Array.Empty<string>(),arguments=new{artifactId=s.Id,format="docx",title="产品交付说明",visibility="shared",productId=f.Product}}};
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("prepare_operations",new{steps}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(s.Chat,Guid.NewGuid(),"将生成文件入库并关联产品，内部共享");
  var p=Assert.Single((await agent.GetAsync(s.Chat)).Proposals,p=>p.State=="pending");
  Assert.Equal("operations",p.Kind);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_documents"));
  var id=await agent.ConfirmAsync(s.Chat,p.Id,p.Hash);var knowledge=new KnowledgeService(new FixedUser(f.User),f.Db);var doc=await knowledge.GetAsync(id);
  Assert.Equal("shared",doc.Visibility);Assert.Equal(f.Product,Assert.Single(doc.Products).Id);
  Assert.Equal((await s.Service.DownloadAsync(s.Id,"docx")).Data,(await knowledge.VersionAsync(doc.LatestVersionId,true)).Data);
 });

 [PostgreSqlFact]
 public Task Artifact_exchange_cleanup_keeps_later_references_and_historical_cleanup_starts_grace()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await GeneratedArtifact(f);
  var later=Guid.NewGuid();await f.Agent.SendAsync(s.Chat,later,"继续引用这份产物");
  Assert.Contains(s.Id,JsonSerializer.Deserialize<AgentGuard>((await f.Agent.GetAsync(s.Chat)).Turns.Last().GuardJson)!.Artifacts);
  await f.Agent.DeleteExchangeAsync(s.Chat,s.Turn);
  Assert.Single(await s.Service.ListAsync(s.Chat));
  // Removing the last referencing turn must also release an artifact whose original turn was already deleted.
  await f.Agent.DeleteExchangeAsync(s.Chat,later);
  Assert.Empty(await s.Service.ListAsync(s.Chat));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files WHERE conversation_id=@Chat",new{s.Chat}));
  Assert.Empty(JsonSerializer.Deserialize<AgentGuard>((await f.Agent.GetAsync(s.Chat)).Conversation.GuardJson)!.Artifacts);
  var historic=await GeneratedArtifact(f);File.SetLastWriteTimeUtc(f.Db.Files.PathFor(historic.File.FileId),DateTime.UtcNow.AddDays(-3));
  await f.Sql.ExecuteAsync("UPDATE agent_conversations SET closed=true WHERE id=@Chat",new{historic.Chat});
  await new FileCleanupService(f.Db).CleanUnreferencedAsync();
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_artifacts WHERE id=@Id",new{historic.Id}));
  Assert.True(File.Exists(f.Db.Files.PathFor(historic.File.FileId)));
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT cleanup_after>now()+interval '23 hours' FROM stored_files WHERE id=@FileId",historic.File));
 });

 static async Task<(Guid Chat,Guid Turn,Guid Id,AgentArtifactFile File,AgentArtifactService Service)> GeneratedArtifact(Fixture f)
 {
  await f.Db.RunAsync(async db=>{var a=await db.ActorAsync(f.User);var p=await db.AgentPolicyAsync(a.CompanyId);p.EnableArtifacts=true;await db.SaveAgentPolicyAsync(a,p);return true;});
  f.Model.Mode="text";var chat=await f.Agent.CreateAsync();var turn=Guid.NewGuid();
  var source=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"来源.txt",new MemoryStream(System.Text.Encoding.UTF8.GetBytes("来源正文")));
  var brain=new OperationSequenceBrain(("list_conversation_files",new{}),("prepare_artifact",new{title="交付说明",layout="report",blocks=new[]{new{kind="paragraph",text="原始生成文件正文",columns=(string[]?)null,rows=(string[][]?)null,target=(object?)null,fields=(string[]?)null,svg=(string?)null}},sources=new[]{new{kind="file",id=source}}}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,turn,"生成交付说明");
  await f.Db.RunAsync(async db=>{await db.AddTurnFilesAsync(await db.ActorAsync(f.User),chat,turn,[source]);return true;});
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);var id=await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var service=new AgentArtifactService(new FixedUser(f.User),f.Db,new WordArtifactRenderer());var file=await service.RenderAsync(new(id,"docx"));
  return(chat,turn,id,file,service);
 }
 static async Task<(AgentService Agent,AgentProposal Proposal)> PrepareArtifactImport(Fixture f,Guid chat,Guid id)
 {
  var brain=new OperationSequenceBrain(("prepare_artifact_knowledge",new{artifactId=id,format="docx",title="留存交付说明",visibility="private",productId=(Guid?)null}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"将交付说明存入资料库，仅本人可见");
  var view=await agent.GetAsync(chat);var proposals=view.Proposals.Where(p=>p.State=="pending").ToArray();
  Assert.True(proposals.Length==1,brain.Feedback+" | "+view.Turns.Last().Error);
  return(agent,proposals.Single());
 }
}
