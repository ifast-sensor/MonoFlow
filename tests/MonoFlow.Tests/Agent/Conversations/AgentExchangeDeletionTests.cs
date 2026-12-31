using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Exchange_delete_removes_confirmation_chain_and_preserves_saved_business_and_later_messages()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);
  await f.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);f.Model.Mode="text";await f.Agent.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true);var continuation=(await f.Agent.GetAsync(chat)).Turns.Last();
  var later=Guid.NewGuid();await f.Agent.SendAsync(chat,later,"保留后续问题");
  await f.Sql.ExecuteAsync("UPDATE agent_conversations SET maf_state_json='old state',maf_state_scope='old scope' WHERE id=@chat",new{chat});
  await f.Agent.DeleteExchangeAsync(chat,continuation.Id);
  var view=await f.Agent.GetAsync(chat);Assert.Equal(later,Assert.Single(view.Turns).Id);Assert.Empty(view.Proposals);Assert.All(view.Events,e=>Assert.Equal(later,e.TurnId));
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_turns WHERE conversation_id=@chat AND deleted_at IS NOT NULL",new{chat}));
  Assert.Equal("confirmed",await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_proposals WHERE id=@Id",proposal));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.Equal("",await f.Sql.ExecuteScalarAsync<string>("SELECT maf_state_json FROM agent_conversations WHERE id=@chat",new{chat}));
  Assert.Equal("保留后续问题",view.Conversation.Title);Assert.Equal("保留后续问题",Assert.Single(await f.Agent.ListAsync()).Preview);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.RespondToProposalAsync(chat,proposal.Id,proposal.Hash,true));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));
 });
 [PostgreSqlFact]
 public Task Exchange_delete_excludes_originals_from_model_history_and_cleans_unreferenced_uploads()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var probe=new ContextProbeModel(f.Model){AnswerOnly=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();
  var bytes=Encoding.UTF8.GetBytes("REMOVE_THIS_ATTACHMENT");await agent.SendAsync(chat,turn,"REMOVE_THIS_REQUEST",uploads:[new(Guid.NewGuid(),"discard.txt",bytes.Length,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),()=>new MemoryStream(bytes))]);
  var file=Assert.Single((await agent.GetAsync(chat)).Turns.Single().Attachments);var actor=await f.Workspace.MeAsync();
  await agent.DeleteExchangeAsync(chat,turn);var empty=await agent.GetAsync(chat);Assert.Empty(empty.Turns);Assert.Empty(empty.Events);Assert.Empty(empty.Proposals);Assert.Equal("default",empty.Conversation.TitleSource);Assert.Equal("",Assert.Single(await agent.ListAsync()).Preview);
  await f.Db.RunAsync(async db=>{Assert.Empty(await db.ConversationFilesAsync(actor,chat));Assert.Empty(await db.AgentToolResultsAsync(actor,turn,true));Assert.Null(await db.ConversationFileMetadataAsync(actor,file.Id));Assert.Null(await db.CollaborationProfileJobAsync(actor,turn));return true;});
  probe.Snapshots.Clear();await agent.SendAsync(chat,Guid.NewGuid(),"继续处理新问题");Assert.DoesNotContain("REMOVE_THIS",JsonSerializer.Serialize(probe.Snapshots));Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Single().State);
  var recall=new DeletedHistoryProbe(turn);var recalling=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(recall));await recalling.SendAsync(chat,Guid.NewGuid(),"查找删除的历史");Assert.Contains("\"total\":0",recall.SearchResult);Assert.Equal("ready",(await recalling.GetAsync(chat)).Turns.Last().State);Assert.Contains("blocked",recall.BlockedResult);
 });
 [PostgreSqlFact]
 public Task Exchange_delete_enforces_owner_conversation_and_running_guards_and_invalidates_pending_cards()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var turn=Guid.NewGuid();await f.Agent.SendAsync(chat,turn,"准备报价");var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);var peer=await GroupUser(f,"exchange-peer");
  await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.DeleteExchangeAsync(chat,turn));var other=await f.Agent.CreateAsync();await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.DeleteExchangeAsync(other,turn));
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"群聊",[]));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.DeleteExchangeAsync(group,turn));
  f.Model.Mode="text";f.Model.During=()=>Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.DeleteExchangeAsync(chat,turn));await f.Agent.SendAsync(chat,Guid.NewGuid(),"处理中");f.Model.During=null;
  // A newer pending card is also based on the prior context, so deletion invalidates it.
  f.Model.Mode="normal";await f.Agent.SendAsync(chat,Guid.NewGuid(),"另一个提案");var pending=(await f.Agent.GetAsync(chat)).Proposals.Last();await f.Agent.DeleteExchangeAsync(chat,turn);
  Assert.All((await f.Agent.GetAsync(chat)).Proposals,p=>Assert.Equal("superseded",p.State));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(chat,pending.Id,pending.Hash));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.DeleteExchangeAsync(chat,turn));
 });
 [PostgreSqlFact]
 public Task Exchange_delete_keeps_confirmed_source_bytes_but_hides_them_from_conversation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await EnableOperations(f);var s=await DocumentOperationsSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"准备订单和合同原件");var proposal=Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals);await s.Agent.ConfirmAsync(s.Chat,proposal.Id,proposal.Hash);
  await f.Db.RunAsync(async db=>{await db.AddTurnFilesAsync(await db.ActorAsync(f.User),s.Chat,proposal.TurnId,[s.File]);return true;});
  var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var original=(await files.DownloadAsync(s.File)).Data;
  await s.Agent.DeleteExchangeAsync(s.Chat,proposal.TurnId);Assert.Empty((await s.Agent.GetAsync(s.Chat)).Turns);Assert.Equal(original,await StoredFileTest.Read(f.Db,f.Sql,"conversation_files",s.File));
  await Assert.ThrowsAsync<RuleViolation>(()=>files.DownloadAsync(s.File));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
 });
 sealed class DeletedHistoryProbe(Guid deleted):IAgentModel
 {
  int calls;public string SearchResult="",BlockedResult="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(calls++==0)return Task.FromResult(new AgentModelReply("",new("search","search_conversation_history",JsonSerializer.Serialize(new{query="REMOVE_THIS",offset=0,limit=10}))));
   if(calls>2){BlockedResult=Content(JsonSerializer.SerializeToElement(messages.Last()));return Task.FromResult(new AgentModelReply("该历史不可访问。"));}
   SearchResult=JsonSerializer.SerializeToElement(messages).EnumerateArray().Last(m=>m.GetProperty("role").GetString()=="tool").GetProperty("content").GetString()!;
   return Task.FromResult(new AgentModelReply("",new("read","read_conversation_message",JsonSerializer.Serialize(new{turnId=deleted,part="input",offset=0,limit=100}))));
  }
 }
}
