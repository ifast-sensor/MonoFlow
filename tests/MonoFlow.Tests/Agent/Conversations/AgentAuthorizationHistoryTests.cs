using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Private_permission_gain_keeps_existing_history_and_exposes_new_tools()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var peer=await GroupUser(f,"permission-gain",[]);f.Model.Mode="help";
  var chat=await peer.Agent.CreateAsync();await peer.Agent.SendAsync(chat,Guid.NewGuid(),"怎样使用系统");
  var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="permission-gain");role.Grants=[new("product.view",DataScope.All)];await f.Workspace.SaveRoleAsync(role);
  Assert.NotEmpty((await peer.Agent.GetAsync(chat)).Turns.Single().Answer);var probe=new HistoryProbe();probe.Plan(new HistoryRequest("get_product",new{id=f.Product}));var agent=new AgentService(new FixedUser(peer.Id),f.Db,new ProposalRequestModel(probe));await agent.SendAsync(chat,Guid.NewGuid(),"继续了解产品");
  Assert.Equal(2,(await agent.GetAsync(chat)).Turns.Count);Assert.Equal(f.Product,Assert.Single(probe.Results).GetProperty("product").GetProperty("id").GetGuid());Assert.Single(await agent.ListAsync());
 });

 [PostgreSqlFact]
 public Task Private_revocation_hides_only_protected_content_from_view_context_and_recall_and_allows_continuation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var old=Guid.NewGuid();await f.Agent.SendAsync(chat,old,"准备报价");
  var proposal=Assert.Single((await f.Agent.GetAsync(chat)).Proposals);await f.Sql.ExecuteAsync("UPDATE agent_turns SET answer='PRIVATE_PRICE_FACT' WHERE id=@old; DELETE FROM role_grants WHERE permission='product.price.read'",new{old});
  var view=await f.Agent.GetAsync(chat);var hidden=Assert.Single(view.Turns);Assert.True(hidden.ContentRestricted);Assert.Empty(hidden.Answer);Assert.Equal("准备报价",hidden.Input);Assert.Empty(view.Proposals);Assert.Empty(view.Events);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));
  var probe=new HistoryProbe();probe.Plan(new HistoryRequest("search_conversation_history",new{query="准备报价",offset=0,limit=10}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));await agent.SendAsync(chat,Guid.NewGuid(),"继续咨询使用方法");
  Assert.Equal(0,Assert.Single(probe.Results).GetProperty("total").GetInt32());Assert.DoesNotContain("PRIVATE_PRICE_FACT",probe.LastMessages);Assert.DoesNotContain("秘密条款",probe.LastMessages);
  view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Last().State);Assert.False(view.Turns.Last().ContentRestricted);Assert.NotEmpty(view.Turns.Last().Answer);
  probe.Plan(new HistoryRequest("read_conversation_message",new{turnId=old,part="progress",offset=0,limit=8000}));await agent.SendAsync(chat,Guid.NewGuid(),"读取旧处理记录");AssertBlockedReceipt(probe.Results);Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
  await f.Sql.ExecuteAsync("INSERT INTO role_grants SELECT company_id,id,'product.price.read','All' FROM roles ON CONFLICT DO NOTHING");
  view=await agent.GetAsync(chat);Assert.Equal("PRIVATE_PRICE_FACT",view.Turns.First().Answer);Assert.False(view.Turns.First().ContentRestricted);Assert.Equal("superseded",view.Proposals.First().State);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]
 public Task Private_inflight_read_revocation_finishes_failed_and_does_not_lock_next_request()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");f.Model.Mode="text";
  f.Model.During=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.price.read'");var turn=Guid.NewGuid();await f.Agent.SendAsync(chat,turn,"继续处理");f.Model.During=null;
  Assert.Equal("failed",await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_turns WHERE id=@turn",new{turn}));Assert.Equal("",await f.Sql.ExecuteScalarAsync<string>("SELECT answer FROM agent_turns WHERE id=@turn",new{turn}));
  await f.Agent.SendAsync(chat,Guid.NewGuid(),"换个问题");var view=await f.Agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Last().State);Assert.NotEmpty(view.Turns.Last().Answer);Assert.Empty(view.Proposals);
 });

 [PostgreSqlFact]
 public Task Private_permission_change_invalidates_cached_summary_of_restricted_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET context_window=128000");var probe=new ContextProbeModel(f.Model){AnswerOnly=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));
  var chat=await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(chat,first,"contract.pdf 中的保密约定");var guard=JsonSerializer.Serialize(new AgentGuard{ProductPrices=true});
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=@guard WHERE id=@first",new{first,guard});await SeedLongContext(f,first);await agent.SendAsync(chat,Guid.NewGuid(),"先整理背景");Assert.NotEmpty(probe.Summaries);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.price.read'");probe.Snapshots.Clear();await agent.SendAsync(chat,Guid.NewGuid(),"只介绍系统用法");
  var messages=InitialRequest(probe);Assert.DoesNotContain("contract.pdf",JsonSerializer.Serialize(messages));Assert.DoesNotContain(messages,m=>(m.GetProperty("content").GetString()??"").StartsWith("[较早会话背景摘要]"));Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
 });

}
