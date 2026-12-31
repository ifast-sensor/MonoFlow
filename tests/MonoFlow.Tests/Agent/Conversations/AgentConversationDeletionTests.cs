using System.Text;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Personal_delete_closes_access_invalidates_pending_work_and_cleans_unreferenced_files()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var file=await files.UploadAsync(chat,Guid.NewGuid(),"临时资料.txt",new MemoryStream(Encoding.UTF8.GetBytes("仅会话使用")));
  await f.Db.RunAsync(async db=>{await db.AddTurnFilesAsync(await db.ActorAsync(f.User),chat,proposal.TurnId,[file]);return true;});
  Assert.True(await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM user_collaboration_profile_jobs")>0);
  await f.Agent.DeleteAsync(chat);await f.Agent.DeleteAsync(chat);
  Assert.Empty(await f.Agent.ListAsync());Assert.Empty(await f.Agent.ListAsync(true));Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT closed FROM agent_conversations WHERE id=@chat",new{chat}));
  Assert.Equal("superseded",await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_proposals WHERE id=@Id",proposal));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_turn_files"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM user_collaboration_profile_jobs"));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.GetAsync(chat));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(chat,Guid.NewGuid(),"继续"));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.RestoreAsync(chat));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.RenameAsync(chat,"恢复名称"));await Assert.ThrowsAsync<RuleViolation>(()=>files.DownloadAsync(file));await Assert.ThrowsAsync<RuleViolation>(()=>files.UploadAsync(chat,Guid.NewGuid(),"新资料.txt",new MemoryStream(Encoding.UTF8.GetBytes("不能上传"))));
  await f.Agent.ProcessCollaborationProfileAsync(proposal.TurnId);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='agent.conversation.delete'"));
 });

 [PostgreSqlFact]
 public Task Personal_delete_is_owner_only_allows_archived_history_and_permission_changes_and_rejects_running_turns()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);f.Model.Mode="text";var chat=await f.Agent.CreateAsync();var peer=await GroupUser(f,"delete-peer");
  await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.DeleteAsync(chat));var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"共享会话",[]));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.DeleteAsync(group));
  f.Model.During=()=>Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.DeleteAsync(chat));await f.Agent.SendAsync(chat,Guid.NewGuid(),"正在处理");f.Model.During=null;
  Assert.False((await f.Agent.GetAsync(chat)).Conversation.Closed);await f.Agent.ArchiveAsync(chat);await f.Agent.DeleteAsync(chat);Assert.Empty(await f.Agent.ListAsync(true));Assert.Equal(group,Assert.Single(await f.Agent.ListAsync()).Id);
  var locked=await f.Agent.CreateAsync();await f.Agent.SendAsync(locked,Guid.NewGuid(),"保留历史");await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.write'");Assert.NotEmpty((await f.Agent.GetAsync(locked)).Turns.Single().Answer);await f.Agent.DeleteAsync(locked);Assert.DoesNotContain(await f.Agent.ListAsync(),c=>c.Id==locked);
 });

 [PostgreSqlFact]
 public Task Personal_delete_preserves_saved_order_contract_attachment_and_published_knowledge()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await EnableOperations(f);var s=await DocumentOperationsSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"准备订单和合同原件");var proposal=Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals);await s.Agent.ConfirmAsync(s.Chat,proposal.Id,proposal.Hash);
  var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var original=(await files.DownloadAsync(s.File)).Data;var contract=Assert.Single((await new ContractService(new FixedUser(f.User),f.Db).PageAsync(new())).Items);var attachments=new AttachmentService(new FixedUser(f.User),f.Db);var attachment=Assert.Single(await attachments.ListAsync(new("contract",contract.Id,contract.VersionId)));
  await s.Agent.DeleteAsync(s.Chat);Assert.Equal(original,(await attachments.DownloadAsync(attachment.Id)).Data);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(original,await StoredFileTest.Read(f.Db,f.Sql,"conversation_files",s.File));Assert.Null(await f.Sql.ExecuteScalarAsync<string>("SELECT extraction_json FROM conversation_files WHERE id=@File",new{s.File}));
  await Assert.ThrowsAsync<RuleViolation>(()=>files.DownloadAsync(s.File));await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.RespondToProposalAsync(s.Chat,proposal.Id,proposal.Hash,true));
  var k=await PrepareKnowledgeFiles(f,true);await k.Agent.ConfirmAsync(k.Chat,k.Proposal.Id,k.Proposal.Hash);var knowledge=new KnowledgeService(new FixedUser(f.User),f.Db);var docs=(await knowledge.ProductPageAsync(f.Product,new())).Items;Assert.Equal(2,docs.Count);
  await k.Agent.DeleteAsync(k.Chat);foreach(var doc in docs){Assert.Equal(doc.Id,(await knowledge.GetAsync(doc.Id)).Id);Assert.NotEmpty((await knowledge.VersionAsync(doc.LatestVersionId)).OriginJson);}
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files WHERE id=@File",new{k.File}));
 });
}
