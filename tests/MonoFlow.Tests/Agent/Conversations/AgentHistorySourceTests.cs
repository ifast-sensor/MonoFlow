using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Saved_commercial_history_uses_current_document_owner_and_still_enforces_amount_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var peer=await GroupUser(f,"history-current-owner");await peer.Agent.SetPreferenceAsync("direct");
  foreach(var kind in new[]{"order","quotation"}){
   f.Model.Kind=kind;var chat=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"归属调整后的历史",[peer.Id]));await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备单据");
   var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);var id=await f.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
   await f.Sql.ExecuteAsync(kind=="order"?"UPDATE orders SET owner_id=@owner WHERE id=@id":"UPDATE quotations SET owner_id=@owner WHERE id=@id",new{owner=peer.Id,id});
   var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="history-current-owner");role.Grants=PermissionCatalog.All.Select(p=>new Grant(p.Code,p.Code.StartsWith(kind+".",StringComparison.Ordinal)?DataScope.Owner:DataScope.All)).ToList();await f.Workspace.SaveRoleAsync(role);
   var view=await peer.Agent.GetAsync(chat);Assert.All(view.Turns,t=>Assert.False(t.ContentRestricted));Assert.Equal("confirmed",Assert.Single(view.Proposals).State);
   role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="history-current-owner");role.Grants.RemoveAll(g=>g.Permission==kind+".amount.read");await f.Workspace.SaveRoleAsync(role);
   view=await peer.Agent.GetAsync(chat);Assert.Contains(view.Turns,t=>t.ContentRestricted);Assert.Empty(view.Proposals);
   role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="history-current-owner");role.Grants=PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToList();await f.Workspace.SaveRoleAsync(role);
  }
 });
 [PostgreSqlFact]
 public Task Saved_customer_receipt_uses_current_owner_instead_of_original_executor()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var peer=await GroupUser(f,"history-customer-owner");await peer.Agent.SetPreferenceAsync("direct");
  var brain=new OperationSequenceBrain(("prepare_customer",new{code="HISTORY-OWNER",name="历史归属客户"}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"客户历史归属",[peer.Id]));await agent.SendAsync(chat,Guid.NewGuid(),"新增客户");var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);var id=await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  await f.Sql.ExecuteAsync("UPDATE customers SET owner_id=@owner WHERE id=@id",new{owner=peer.Id,id});var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="history-customer-owner");role.Grants=[new("customer.view",DataScope.Owner)];await f.Workspace.SaveRoleAsync(role);
  var history=await peer.Agent.GetAsync(chat);Assert.All(history.Turns,t=>Assert.False(t.ContentRestricted));Assert.Equal("confirmed",Assert.Single(history.Proposals).State);
  await f.Sql.ExecuteAsync("UPDATE customers SET owner_id=@owner WHERE id=@id",new{owner=f.User,id});history=await peer.Agent.GetAsync(chat);Assert.Contains(history.Turns,t=>t.ContentRestricted);Assert.Empty(history.Proposals);
 });
 [PostgreSqlFact]
 public Task Confirmed_batch_draft_removal_keeps_history_and_recall_but_rechecks_retained_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var prepared=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),
   ("prepare_operations",new{steps=new[]{new{key="order",tool="prepare_order",arguments=new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=0}}}}}}));
  await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);
  var saved=Assert.Single((await prepared.Agent.GetAsync(prepared.Chat)).Proposals);var step=Assert.Single(JsonSerializer.Deserialize<AgentOperationsPlan>(saved.PreviewJson)!.Steps);
  var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(step.ResultId);await f.Workspace.DeleteAsync("order",[new(order.Id,order.Version)]);
  var view=await prepared.Agent.GetAsync(prepared.Chat);Assert.All(view.Turns,t=>Assert.False(t.ContentRestricted));
  var historyStep=Assert.Single(JsonSerializer.Deserialize<AgentOperationsPlan>(Assert.Single(view.Proposals).PreviewJson)!.Steps);Assert.True(historyStep.Proposal.ResultUnavailable);
  var probe=new HistoryProbe();probe.Plan(new HistoryRequest("read_conversation_message",new{turnId=prepared.Proposal.TurnId,part="answer",offset=0,limit=8000}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));await agent.SendAsync(prepared.Chat,Guid.NewGuid(),"回顾已删除草稿的处理结果");Assert.True(Assert.Single(probe.Results).GetProperty("sourcesUnavailable").GetBoolean());Assert.Equal("ready",(await agent.GetAsync(prepared.Chat)).Turns.Last().State);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.amount.read'");view=await agent.GetAsync(prepared.Chat);Assert.Contains(view.Turns,t=>t.ContentRestricted);Assert.Empty(view.Proposals);
 });
 [PostgreSqlFact]
 public Task Unknown_history_source_remains_hidden_and_logs_location_without_reply_body_or_poll_spam()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var log=new HistoryAccessLog();var probe=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe),logger:log);var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"继续讨论");
  var missing=Guid.NewGuid();await f.Sql.ExecuteAsync("UPDATE agent_turns SET answer='PRIVATE_HISTORY_BODY',guard_json=@guard WHERE id=@turn",new{turn,guard=JsonSerializer.Serialize(new AgentGuard{Files=[missing]})});
  for(var i=0;i<2;i++)Assert.True(Assert.Single((await agent.GetAsync(chat)).Turns).ContentRestricted);
  var entry=Assert.Single(log.Entries);Assert.Contains(chat.ToString(),entry);Assert.Contains(turn.ToString(),entry);Assert.Contains("file/"+missing,entry);Assert.DoesNotContain("PRIVATE_HISTORY_BODY",entry);
 });
 sealed class HistoryAccessLog:ILogger<AgentService>
 {
  public List<string> Entries=[];
  public IDisposable? BeginScope<TState>(TState state)where TState:notnull=>null;
  public bool IsEnabled(LogLevel level)=>true;
  public void Log<TState>(LogLevel level,EventId id,TState state,Exception? error,Func<TState,Exception?,string> formatter){var message=formatter(state,error);if(message.StartsWith("Agent history access check failed:",StringComparison.Ordinal))Entries.Add(message);}
 }
 [PostgreSqlFact]
 public Task Repeated_unavailable_sources_do_not_fill_a_400k_window_in_private_or_group_continuations()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await IndexedKnowledge(f,"保留访问范围的旧版本","工作温度20℃",shared:true);
  var hit=Assert.Single(await Knowledge(f).SearchAsync("工作温度"));
  // 重建索引后原段落已失效；后续回合继承相同来源，不能逐回合重复塞进系统消息。
  var references=Enumerable.Range(0,400).Select(_=>new KnowledgeReference(Guid.NewGuid(),hit.VersionId,hit.Title,hit.Revision,hit.Location,hit.Sha256)).ToArray();
  await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET context_window=400000,model='qwen3.8-flash'");
  foreach(var group in new[]{false,true}){
   var probe=new ContextProbeModel(f.Model){AnswerOnly=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe),tokenCounter:new MonoFlow.Infrastructure.AgentTokenCounter());
   var chat=group?await agent.CreateGroupAsync(new(Guid.NewGuid(),"长群聊失效来源",[])):await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(chat,first,"已核对原资料");
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=@guard WHERE id=@first",new{first,guard=JsonSerializer.Serialize(new AgentGuard{Knowledge=references.ToList()})});await SeedLongContext(f,first,group);
   probe.Snapshots.Clear();
   if(group){var message=Guid.NewGuid();await agent.SendGroupMessageAsync(chat,message,"继续",mentions:[ConversationMention.Xiaoyi]);await agent.ReplyToGroupAsync(chat,Guid.NewGuid(),[message],f.User);}
   else await agent.SendAsync(chat,Guid.NewGuid(),"继续");
   var view=await agent.GetAsync(chat);Assert.True(view.Turns.Last().State=="ready",view.Turns.Last().Error);
   var sent=InitialRequest(probe);var notice=Assert.Single(sent.Select(Content),c=>c.Contains("[历史来源状态]"));
   using var json=JsonDocument.Parse(notice.Split("[历史来源状态]",2)[1].Split('\n')[1]);
   var sources=json.RootElement.GetProperty("sources").EnumerateArray().Select(s=>s.GetString()).ToArray();Assert.Equal(references.Length,sources.Length);Assert.Equal(sources.Length,sources.Distinct().Count());
   Assert.All(references,r=>Assert.Contains("knowledge/"+r.ChunkId,sources));Assert.Contains(sent,m=>m.GetProperty("role").GetString()=="user"&&Content(m).Contains("继续"));
  }
 });
 static async Task<(AgentService Agent,Guid Chat,AgentProposal Proposal)> PrepareHistoryRemoval(Fixture f,Guid id)
 {
  var brain=new OperationSequenceBrain(("list_knowledge_documents",new{search="",page=1,productId=(Guid?)null}),("get_knowledge_document",new{documentId=id}),("prepare_knowledge_action",new{documentId=id,action="remove",reason="整理旧资料"}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"按明确要求移除旧资料");var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,brain.Feedback+view.Turns.Single().Error);return(agent,chat,view.Proposals.Single());
 }
 [PostgreSqlFact]
 public Task Removed_knowledge_keeps_authorized_history_and_recall_but_revocation_still_removes_all_context()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"历史来源","工作温度20℃",shared:true);
  var brain=new OperationSequenceBrain(("search_knowledge",new{query="工作温度",productId=(Guid?)null}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(chat,first,"查阅工作温度");
  var before=await agent.GetAsync(chat);var reference=Assert.Single(before.Knowledge);var answer=before.Turns.Single().Answer;Assert.NotEmpty(answer);
  var document=await Knowledge(f).GetAsync(id);await Knowledge(f).ActAsync(new(id,document.Version,Guid.NewGuid(),"整理过期资料"),"remove");
  var view=await agent.GetAsync(chat);var turn=Assert.Single(view.Turns);Assert.False(turn.ContentRestricted);Assert.Equal(answer,turn.Answer);Assert.Contains("knowledge/"+reference.ChunkId,turn.UnavailableSources);Assert.NotEmpty(view.Events);
  await Assert.ThrowsAsync<RuleViolation>(()=>Knowledge(f).CitationAsync(reference.ChunkId));await Assert.ThrowsAsync<RuleViolation>(()=>Knowledge(f).GetAsync(id));
  var probe=new HistoryProbe();probe.Plan(new HistoryRequest("read_conversation_message",new{turnId=first,part="answer",offset=0,limit=8000}));agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));await agent.SendAsync(chat,Guid.NewGuid(),"回顾当时的结论");
  var receipt=Assert.Single(probe.Results);Assert.True(receipt.GetProperty("sourcesUnavailable").GetBoolean());Assert.Equal(answer,receipt.GetProperty("text").GetString());Assert.Contains("历史来源状态",System.Text.RegularExpressions.Regex.Unescape(probe.LastMessages));Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='knowledge.view'");view=await agent.GetAsync(chat);Assert.All(view.Turns,t=>Assert.True(t.ContentRestricted));Assert.Empty(view.Events);
  probe.Plan(new HistoryRequest("search_conversation_history",new{query="工作温度",offset=0,limit=10}));await agent.SendAsync(chat,Guid.NewGuid(),"换个话题");Assert.Equal(0,Assert.Single(probe.Results).GetProperty("total").GetInt32());Assert.DoesNotContain(reference.ChunkId.ToString(),probe.LastMessages);Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
 });
 [PostgreSqlFact]
 public Task Reindexed_citation_is_unavailable_but_unknown_version_metadata_remains_restricted()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await IndexedKnowledge(f,"重建索引资料","工作温度20℃");var hit=Assert.Single(await Knowledge(f).SearchAsync("工作温度"));var probe=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(chat,first,"历史结论");
  var reference=new KnowledgeReference(hit.Id,hit.VersionId,hit.Title,hit.Revision,hit.Location,hit.Sha256);var guard=new AgentGuard{Knowledge=[reference]};await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=@guard WHERE id=@first; DELETE FROM knowledge_chunks WHERE id=@chunk",new{first,guard=JsonSerializer.Serialize(guard),chunk=hit.Id});
  var turn=Assert.Single((await agent.GetAsync(chat)).Turns);Assert.False(turn.ContentRestricted);Assert.Contains("knowledge/"+hit.Id,turn.UnavailableSources);
  guard.Knowledge=[reference with{VersionId=Guid.NewGuid()}];await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=@guard WHERE id=@first",new{first,guard=JsonSerializer.Serialize(guard)});turn=Assert.Single((await agent.GetAsync(chat)).Turns);Assert.True(turn.ContentRestricted);Assert.Empty(turn.Answer);
 });
 [PostgreSqlFact]
 public Task Knowledge_removal_receipt_survives_its_own_operation_and_no_longer_needs_write_permission()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"移除回执","历史工作温度");
  var prepared=await PrepareHistoryRemoval(f,id);
  await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission IN ('knowledge.write','knowledge.remove')");
  var view=await prepared.Agent.GetAsync(prepared.Chat);var proposal=Assert.Single(view.Proposals);Assert.Equal("confirmed",proposal.State);Assert.True(proposal.ResultUnavailable);Assert.All(view.Turns,t=>Assert.False(t.ContentRestricted));Assert.Contains(view.Turns,t=>t.UnavailableSources.Contains("knowledge-document/"+id));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='knowledge.view'");view=await prepared.Agent.GetAsync(prepared.Chat);Assert.Empty(view.Proposals);Assert.All(view.Turns,t=>Assert.True(t.ContentRestricted));
 });
 [PostgreSqlFact]
 public Task Knowledge_batch_removal_keeps_each_confirmed_receipt()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ids=new[]{await IndexedKnowledge(f,"批量移除一","历史工作温度"),await IndexedKnowledge(f,"批量移除二","历史工作温度")};
  var steps=ids.Select((id,index)=>new{key="remove"+index,tool="prepare_knowledge_action",dependsOn=Array.Empty<string>(),arguments=new{documentId=id,action="remove",reason="整理旧资料"}}).ToArray();
  var prepared=await PrepareSequence(f,("list_knowledge_documents",new{search="",page=1,productId=(Guid?)null}),("prepare_operations",new{steps}));
  await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);var view=await prepared.Agent.GetAsync(prepared.Chat);var proposal=Assert.Single(view.Proposals);Assert.Equal("confirmed",proposal.State);Assert.All(view.Turns,t=>Assert.False(t.ContentRestricted));
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PreviewJson)!;Assert.Equal(2,plan.Steps.Count);Assert.All(plan.Steps,s=>Assert.True(s.Proposal.ResultUnavailable));foreach(var id in ids)await Assert.ThrowsAsync<RuleViolation>(()=>Knowledge(f).GetAsync(id));
 });
 [PostgreSqlFact]
 public Task Pending_knowledge_action_is_invalidated_on_source_removal_without_erasing_the_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"待确认来源","历史工作温度");var prepared=await PrepareHistoryRemoval(f,id);
  var d=await Knowledge(f).GetAsync(id);await Knowledge(f).ActAsync(new(id,d.Version,Guid.NewGuid(),"其他入口清理"),"remove");var view=await prepared.Agent.GetAsync(prepared.Chat);Assert.Equal("superseded",Assert.Single(view.Proposals).State);Assert.False(Assert.Single(view.Turns).ContentRestricted);await Assert.ThrowsAsync<RuleViolation>(()=>prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash));
 });
 [PostgreSqlFact]
 public Task Removed_conversation_file_keeps_history_but_cannot_be_downloaded_or_bypass_membership()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var probe=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();var upload=MessageFile("旧原件.txt",Encoding.UTF8.GetBytes("历史文件内容"));await agent.SendAsync(chat,Guid.NewGuid(),"保留当时结论",uploads:[upload]);
  await f.Sql.ExecuteAsync("UPDATE conversation_files SET removed_at=now() WHERE id=@id",new{id=upload.Id});var turn=Assert.Single((await agent.GetAsync(chat)).Turns);Assert.False(turn.ContentRestricted);Assert.Contains("file/"+upload.Id,turn.UnavailableSources);await Assert.ThrowsAsync<RuleViolation>(()=>new ConversationAttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(upload.Id));
  await agent.SendAsync(chat,Guid.NewGuid(),"继续讨论");Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
  var peer=await GroupUser(f,"history-files",[]);Assert.Null(await f.Db.RunAsync(async db=>await db.ConversationFileHistoryAsync(await db.ActorAsync(peer.Id),upload.Id)));
 });
 [PostgreSqlFact]
 public Task Removed_shared_knowledge_still_rechecks_each_group_members_current_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"群聊历史来源","工作温度20℃",shared:true);var peer=await GroupUser(f,"source-history-member",[new("knowledge.view",DataScope.All)]);await peer.Agent.SetPreferenceAsync("direct");var probe=new HistoryProbe();probe.Plan(new HistoryRequest("search_knowledge",new{query="工作温度",productId=(Guid?)null}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"资料讨论",[peer.Id]));await agent.SendAsync(chat,Guid.NewGuid(),"查询工作温度");
  var d=await Knowledge(f).GetAsync(id);await Knowledge(f).ActAsync(new(id,d.Version,Guid.NewGuid(),"清理"),"remove");var view=await peer.Agent.GetAsync(chat);Assert.All(view.Turns,t=>Assert.False(t.ContentRestricted));Assert.NotEmpty(view.Knowledge);
  await f.Sql.ExecuteAsync("UPDATE knowledge_documents SET visibility='private' WHERE id=@id",new{id});view=await peer.Agent.GetAsync(chat);Assert.All(view.Turns,t=>Assert.True(t.ContentRestricted));Assert.Empty(view.Events);Assert.All(view.Turns,t=>Assert.Empty(t.UnavailableSources));
  probe.Plan(new HistoryRequest("search_conversation_history",new{query="工作温度",offset=0,limit=10}));await agent.SendAsync(chat,Guid.NewGuid(),"查历史");Assert.Equal(0,Assert.Single(probe.Results).GetProperty("total").GetInt32());Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
 });
 [PostgreSqlFact]
 public Task Removed_artifact_source_keeps_receipt_but_disables_file_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var artifact=await GeneratedArtifact(f);await f.Sql.ExecuteAsync("UPDATE conversation_files SET removed_at=now() WHERE conversation_id=@Chat",new{artifact.Chat});
  var view=await f.Agent.GetAsync(artifact.Chat);Assert.All(view.Turns,t=>Assert.False(t.ContentRestricted));Assert.True(Assert.Single(view.Proposals).ResultUnavailable);Assert.Contains(view.Turns,t=>t.UnavailableSources.Contains("artifact/"+artifact.Id));await Assert.ThrowsAsync<RuleViolation>(()=>artifact.Service.DownloadAsync(artifact.Id,"docx"));
  var probe=new HistoryProbe();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));await agent.SendAsync(artifact.Chat,Guid.NewGuid(),"继续讨论历史结果");Assert.Equal("ready",(await agent.GetAsync(artifact.Chat)).Turns.Last().State);
 });
 [PostgreSqlFact]
 public Task Source_removal_invalidates_cached_summary_and_passes_current_availability_to_model()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"上下文来源","历史工作温度");await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET context_window=128000");var probe=new ContextProbeModel(f.Model){AnswerOnly=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));var chat=await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(chat,first,"contract.pdf 中的约定");
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=@guard WHERE id=@first",new{first,guard=JsonSerializer.Serialize(new AgentGuard{KnowledgeDocuments=[id]})});await SeedLongContext(f,first);await agent.SendAsync(chat,Guid.NewGuid(),"整理上下文");Assert.NotEmpty(probe.Summaries);var state=await f.Sql.ExecuteScalarAsync<string>("SELECT maf_state_scope FROM agent_conversations WHERE id=@chat",new{chat});
  var d=await Knowledge(f).GetAsync(id);await Knowledge(f).ActAsync(new(id,d.Version,Guid.NewGuid(),"过期资料"),"remove");probe.Snapshots.Clear();await agent.SendAsync(chat,Guid.NewGuid(),"回顾约定");var messages=JsonSerializer.Serialize(InitialRequest(probe));Assert.Contains("历史来源状态",System.Text.RegularExpressions.Regex.Unescape(messages));Assert.Contains(id.ToString(),messages);Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);Assert.NotEqual(state,await f.Sql.ExecuteScalarAsync<string>("SELECT maf_state_scope FROM agent_conversations WHERE id=@chat",new{chat}));
  var unavailableScope=await f.Sql.ExecuteScalarAsync<string>("SELECT maf_state_scope FROM agent_conversations WHERE id=@chat",new{chat});await agent.SendAsync(chat,Guid.NewGuid(),"继续回顾");Assert.Equal(unavailableScope,await f.Sql.ExecuteScalarAsync<string>("SELECT maf_state_scope FROM agent_conversations WHERE id=@chat",new{chat}));
 });
}
