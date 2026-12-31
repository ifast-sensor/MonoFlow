using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 sealed class ProfileBrain:IAgentModel
 {
  public int SummaryCalls;public bool Fail,Invalid;public Func<Task>? DuringSummary,DuringReply;
  public List<JsonElement[]> Replies=[];public string LastSummaryInput="";
  public async Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   token.ThrowIfCancellationRequested();
   if(tools.Count>0){Replies.Add(JsonSerializer.SerializeToElement(messages).EnumerateArray().Select(x=>x.Clone()).ToArray());if(DuringReply is not null)await DuringReply();if(Fail)throw new RuleViolation("模型服务暂时不可用，请稍后重试。");return new("已解释操作方法。");}
   SummaryCalls++;LastSummaryInput=JsonSerializer.Serialize(messages);if(DuringSummary is not null)await DuringSummary();
   return new(Invalid?"not JSON":new CollaborationProfileProjection("偏好简洁说明","倾向先分析后实施","重视测试及实际运行证据","倾向可直接使用的交付物","关注设备销售业务流程").ToJson());
  }
 }
 [PostgreSqlFact]public Task Personal_profile_is_generated_asynchronously_refreshed_every_three_turns_and_reused()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var brain=new ProfileBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var c=await agent.CreateAsync();var key=Guid.NewGuid();
  await agent.SendAsync(c,key,"先分析流程，再实施；请给出运行证据。");
  var profile=await agent.CollaborationProfileAsync();Assert.Equal(1,profile.ObservedTurnCount);Assert.Empty(profile.Summary);Assert.Equal(0,brain.SummaryCalls);
  await agent.ProcessCollaborationProfileAsync(key);profile=await agent.CollaborationProfileAsync();Assert.Contains("先分析后实施",profile.Summary);Assert.Equal("test",profile.GeneratedByModel);Assert.NotNull(profile.GeneratedAt);
  await agent.SendAsync(c,key,"先分析流程，再实施；请给出运行证据。");await agent.ProcessCollaborationProfileAsync(key);Assert.Equal(1,(await agent.CollaborationProfileAsync()).ObservedTurnCount);Assert.Equal(1,brain.SummaryCalls);
  var second=Guid.NewGuid();await agent.SendAsync(c,second,"请简洁说明下一步。");await agent.ProcessCollaborationProfileAsync(second);Assert.Equal(1,brain.SummaryCalls);
  Assert.Contains(brain.Replies.Last(),m=>m.GetProperty("role").GetString()=="system"&&(m.GetProperty("content").GetString()??"").Contains("[个人协作偏好摘要]"));
  var third=Guid.NewGuid();await agent.SendAsync(c,third,"给一个可以直接使用的结果。");await agent.ProcessCollaborationProfileAsync(third);Assert.Equal(2,brain.SummaryCalls);Assert.Equal(3,(await agent.CollaborationProfileAsync()).ObservedTurnCount);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM user_collaboration_profile_jobs"));
  Assert.DoesNotContain(await f.Workspace.AuditAsync(),e=>e.Details.Contains("先分析后实施"));
 });
 [PostgreSqlFact]public Task Personal_profile_stays_private_and_failed_or_group_turns_are_not_observed()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var brain=new ProfileBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var c=await agent.CreateAsync();var key=Guid.NewGuid();await agent.SendAsync(c,key,"简洁说明。");await agent.ProcessCollaborationProfileAsync(key);
  var user=new UserEdit{Login="profile-other",Name="其他使用者",Password="long-test-password",Roles=[]};await f.Workspace.SaveUserAsync(user);var other=new AgentService(new FixedUser(user.Id),f.Db,new ProposalRequestModel(brain));
  Assert.Empty((await other.CollaborationProfileAsync()).Summary);await other.ProcessCollaborationProfileAsync(key);var own=await other.CreateAsync();await other.SendAsync(own,Guid.NewGuid(),"介绍用法");Assert.DoesNotContain(brain.Replies.Last(),m=>(m.GetProperty("content").GetString()??"").Contains("[个人协作偏好摘要]"));
  var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"偏好隔离群聊",[],"共同讨论"));await agent.SendAsync(group,Guid.NewGuid(),"请解释用法");Assert.DoesNotContain(brain.Replies.Last(),m=>(m.GetProperty("content").GetString()??"").Contains("[个人协作偏好摘要]"));
  brain.Fail=true;await agent.SendAsync(c,Guid.NewGuid(),"失败回合");Assert.Equal(1,(await agent.CollaborationProfileAsync()).ObservedTurnCount);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM user_collaboration_profile_jobs WHERE user_id=@User",new{f.User}));
  Assert.Empty((await other.CollaborationProfileAsync()).Summary);
 });
 [PostgreSqlFact]public Task Pause_and_clear_invalidate_pending_and_inflight_learning_and_do_not_replay_old_turns()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var brain=new ProfileBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var c=await agent.CreateAsync();var first=Guid.NewGuid();await agent.SendAsync(c,first,"先分析");await agent.ProcessCollaborationProfileAsync(first);
  var p=await agent.CollaborationProfileAsync();await agent.SetCollaborationProfileEnabledAsync(false,p.Revision);await Assert.ThrowsAsync<RuleViolation>(()=>agent.ClearCollaborationProfileAsync(p.Revision));
  await agent.SendAsync(c,Guid.NewGuid(),"暂停期间的消息");Assert.DoesNotContain(brain.Replies.Last(),m=>(m.GetProperty("content").GetString()??"").Contains("[个人协作偏好摘要]"));p=await agent.CollaborationProfileAsync();Assert.False(p.Enabled);Assert.NotEmpty(p.Summary);Assert.Equal(1,p.ObservedTurnCount);
  await agent.SetCollaborationProfileEnabledAsync(true,p.Revision);p=await agent.CollaborationProfileAsync();await agent.ClearCollaborationProfileAsync(p.Revision);
  var key=Guid.NewGuid();await agent.SendAsync(c,key,"重新学习的消息");brain.DuringSummary=async()=>{var current=await agent.CollaborationProfileAsync();await agent.ClearCollaborationProfileAsync(current.Revision);};await agent.ProcessCollaborationProfileAsync(key);p=await agent.CollaborationProfileAsync();Assert.Empty(p.Summary);Assert.Equal(0,p.ObservedTurnCount);
  brain.DuringSummary=null;brain.DuringReply=async()=>{var current=await agent.CollaborationProfileAsync();await agent.ClearCollaborationProfileAsync(current.Revision);};await agent.SendAsync(c,Guid.NewGuid(),"清除时尚未结束的回合");Assert.Equal(0,(await agent.CollaborationProfileAsync()).ObservedTurnCount);
  brain.DuringReply=null;var fresh=Guid.NewGuid();await agent.SendAsync(c,fresh,"新的有效回合");await agent.ProcessCollaborationProfileAsync(fresh);Assert.NotEmpty((await agent.CollaborationProfileAsync()).Summary);Assert.Equal(1,(await agent.CollaborationProfileAsync()).ObservedTurnCount);
 });
 [PostgreSqlFact]public Task Profile_learning_rechecks_source_access_and_rejects_invalid_model_output()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var brain=new ProfileBrain{Invalid=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var c=await agent.CreateAsync();var key=Guid.NewGuid();await agent.SendAsync(c,key,"分析要求");await Assert.ThrowsAsync<RuleViolation>(()=>agent.ProcessCollaborationProfileAsync(key));Assert.Empty((await agent.CollaborationProfileAsync()).Summary);
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=@guard WHERE id=@key",new{key,guard=JsonSerializer.Serialize(new AgentGuard{Products=[f.Product]})});
  brain.Invalid=false;brain.DuringSummary=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.view'");
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ProcessCollaborationProfileAsync(key));Assert.Equal(2,brain.SummaryCalls);Assert.Empty((await agent.CollaborationProfileAsync()).Summary);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ProcessCollaborationProfileAsync(key));Assert.Equal(2,brain.SummaryCalls);
 });
 [Fact]public void Profile_projection_rejects_extra_missing_duplicate_fields_and_unbounded_values()
 {
  var p=new CollaborationProfileProjection("简洁","先分析","实际证据","文本","业务流程");Assert.Equal(p,CollaborationProfileProjection.Parse(p.ToJson()));
  Assert.Throws<RuleViolation>(()=>CollaborationProfileProjection.Parse(p.ToJson()[..^1]+",\"secret\":\"x\"}"));
  Assert.Throws<RuleViolation>(()=>CollaborationProfileProjection.Parse("{}"));
  Assert.Throws<RuleViolation>(()=>CollaborationProfileProjection.Parse(p.ToJson().Replace("technicalContext","communicationStyle")));
  Assert.Throws<RuleViolation>(()=>CollaborationProfileProjection.Parse((p with{CommunicationStyle=new string('x',121)}).ToJson()));
  Assert.Throws<RuleViolation>(()=>CollaborationProfileProjection.Parse((p with{WorkflowPreference=""}).ToJson()));
 }
}
