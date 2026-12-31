using System.Text;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Clear_group_history_requires_current_owner_and_idle_open_group()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var peer=await GroupUser(f,"clear-peer");
  await peer.Agent.SetPreferenceAsync("direct");
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"群主移交",[],"入群前记录"));
  await f.Agent.InviteAsync(group,peer.Id);
  var personal=await f.Agent.CreateAsync();
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ClearGroupHistoryAsync(personal));
  await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.ClearGroupHistoryAsync(group));
  f.Model.Mode="text";
  f.Model.During=()=>Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ClearGroupHistoryAsync(group));
  await f.Agent.SendAsync(group,Guid.NewGuid(),"处理中");
  f.Model.During=null;
  await f.Agent.TransferGroupAsync(group,peer.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ClearGroupHistoryAsync(group));
  Assert.Equal(2,(await f.Agent.GetAsync(group)).Turns.Count);
  Assert.Single((await peer.Agent.GetAsync(group)).Turns);
  await peer.Agent.ClearGroupHistoryAsync(group);
  Assert.Empty((await f.Agent.GetAsync(group)).Turns);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='group.history.clear'"));
  await peer.Agent.CloseGroupAsync(group);
  await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.ClearGroupHistoryAsync(group));
 });

 [PostgreSqlFact]
 public Task Clear_group_history_refreshes_all_members_and_starts_fresh_without_resetting_join_boundaries()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var peer=await GroupUser(f,"clear-member");
  await peer.Agent.SetPreferenceAsync("direct");
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"长期协作",[],"入群前"));
  await f.Agent.InviteAsync(group,peer.Id);
  await peer.Agent.SetConfirmationModeAsync(group,"automatic");
  var other=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"其他群",[],"原样保留"));
  var old=Guid.NewGuid();
  var upload=MessageFile("REMOVE_THIS.txt",Encoding.UTF8.GetBytes("REMOVE_THIS_ATTACHMENT"));
  await f.Agent.SendGroupMessageAsync(group,old,"REMOVE_THIS_MESSAGE",[upload],mentions:[ConversationMention.User(peer.Id)]);
  await peer.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"REMOVE_THIS_REPLY");
  var window=new AgentTurnWindow(Limit:1,DeferHistory:true);
  var previous=await peer.Agent.GetAsync(group,window);
  Assert.True(previous.HasEarlier);
  Assert.Contains((await peer.Agent.PreferencesAsync()).Notices,n=>n.Kind=="mention");

  await f.Agent.ClearGroupHistoryAsync(group);
  var empty=await peer.Agent.RefreshAsync(group,previous,window);
  Assert.Empty(empty.Turns);Assert.False(empty.HasEarlier);
  Assert.Empty((await f.Agent.GetAsync(group,new(Target:old))).Turns);
  Assert.Equal(previous.Members,empty.Members);
  Assert.Equal("长期协作",empty.Conversation.Title);Assert.Equal(f.User,empty.Conversation.OwnerId);
  Assert.Equal("automatic",empty.Conversation.ConfirmationMode);
  Assert.Equal("manual",(await f.Agent.GetAsync(group)).Conversation.ConfirmationMode);
  Assert.Equal("",Assert.Single((await peer.Agent.ListPageAsync()).Items).Preview);
  Assert.DoesNotContain((await peer.Agent.PreferencesAsync()).Notices,n=>n.Kind=="mention");
  Assert.Equal("原样保留",Assert.Single((await f.Agent.GetAsync(other)).Turns).Input);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_files WHERE id=@Id",new{upload.Id}));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ReplyToGroupAsync(group,Guid.NewGuid(),[old],f.User));

  await peer.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"新话题");
  var brain=new ContextBrain();
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SendAsync(group,Guid.NewGuid(),"总结讨论");
  Assert.Contains("新话题",brain.Context);Assert.DoesNotContain("REMOVE_THIS",brain.Context);
  Assert.Equal(2,(await peer.Agent.GetAsync(group)).Turns.Count);
  var recall=new DeletedHistoryProbe(old);
  await new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(recall)).SendAsync(group,Guid.NewGuid(),"查询之前的记录");
  Assert.Contains("\"total\":0",recall.SearchResult);Assert.Contains("blocked",recall.BlockedResult);
 });

 [PostgreSqlFact]
 public Task Clear_group_history_invalidates_pending_approvals_but_preserves_confirmed_business()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"报价协作",[]));
  await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");
  var confirmed=Assert.Single((await f.Agent.GetAsync(group)).Proposals);
  var quotation=await f.Agent.ConfirmAsync(group,confirmed.Id,confirmed.Hash);
  await f.Agent.SendAsync(group,Guid.NewGuid(),"再准备报价");
  var before=await f.Agent.GetAsync(group);
  var pending=Assert.Single(before.Proposals,p=>p.State=="pending");
  await f.Sql.ExecuteAsync("UPDATE agent_conversations SET maf_state_json='previous',maf_state_scope='scope' WHERE id=@group",new{group});
  await f.Agent.ClearGroupHistoryAsync(group);
  var empty=await f.Agent.GetAsync(group);
  Assert.Empty(empty.Turns);Assert.Empty(empty.Events);Assert.Empty(empty.Proposals);
  Assert.Empty(empty.Knowledge);Assert.Empty(empty.Documents);
  Assert.True(empty.Conversation.ContextRevision>before.Conversation.ContextRevision);
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT maf_state_json='' AND maf_state_scope='' AND guard_json='{}' FROM agent_conversations WHERE id=@group",new{group}));
  Assert.Equal("superseded",await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_proposals WHERE id=@Id",pending));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(group,pending.Id,pending.Hash));
  Assert.Equal("confirmed",await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_proposals WHERE id=@Id",confirmed));
  Assert.Equal(quotation,await f.Sql.QuerySingleAsync<Guid>("SELECT id FROM quotations"));
 });

 [PostgreSqlFact]
 public Task Clear_group_history_removes_generated_files_and_keeps_published_original_out_of_chat()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  await EnableFileEditing(f);
  var current=new FixedUser(f.User);
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"资料共享",[]));
  var files=new ConversationAttachmentService(current,f.Db);
  var original=Encoding.UTF8.GetBytes("已发布的原始规格内容");
  var file=await files.UploadAsync(group,Guid.NewGuid(),"原件.txt",new MemoryStream(original));
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("list_conversation_files",new{}),
   ("prepare_product_document",ProductDocumentArgs(f.Product,file,null,"shared")));
  var agent=new AgentService(current,f.Db,new ProposalRequestModel(brain));
  var turn=Guid.NewGuid();
  await agent.SendAsync(group,turn,"将原件存入公司共享资料库");
  var proposal=Assert.Single((await agent.GetAsync(group)).Proposals);
  await agent.ConfirmAsync(group,proposal.Id,proposal.Hash);
  var artifacts=new AgentArtifactService(current,f.Db,new WordArtifactRenderer());
  var content=new ArtifactContent("临时文件",[new ArtifactBlock("paragraph","清空后不再提供下载")]);
  var artifact=await artifacts.SaveAsync(new(Guid.NewGuid(),group,turn,"report",content,[]));
  await artifacts.RenderAsync(new(artifact,"docx"));
  await agent.ClearGroupHistoryAsync(group);
  Assert.Empty(await artifacts.ListAsync(group));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_artifact_files WHERE conversation_id=@group",new{group}));
  Assert.Empty(await files.ListAsync(group));
  await Assert.ThrowsAsync<RuleViolation>(()=>files.DownloadAsync(file));
  Assert.Equal(original,await StoredFileTest.Read(f.Db,f.Sql,"conversation_files",file));
  var knowledge=new KnowledgeService(current,f.Db);
  var doc=Assert.Single((await knowledge.ProductPageAsync(f.Product,new())).Items);
  Assert.Equal(original,(await knowledge.VersionAsync(doc.LatestVersionId,true)).Data);
 });
}
