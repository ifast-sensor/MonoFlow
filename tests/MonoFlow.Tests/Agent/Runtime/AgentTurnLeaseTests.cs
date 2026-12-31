using Dapper;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static Task SetRequestLimit(Fixture f,int seconds)=>f.Sql.ExecuteAsync("INSERT INTO agent_runtime_policies(company_id,revision,maximum_rounds,timeout_seconds,instructions,created_by,enable_state_actions) SELECT company_id,1,25,@seconds,'按真实结果回答',id,true FROM users WHERE id=@User",new{seconds,f.User});

 [PostgreSqlFact]public Task Multiple_requests_can_exceed_the_configured_time_without_expiring_the_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,10);
  var brain=new LeaseBrain(async(call,token)=>{await Task.Delay(TimeSpan.FromSeconds(6),token);return call==1?new("",new("read","usage_help","{}")):new("已解释型号与规格的区别。");});
  var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await service.CreateAsync();var watch=System.Diagnostics.Stopwatch.StartNew();await service.SendAsync(chat,Guid.NewGuid(),"解释型号与规格");
  Assert.True(watch.Elapsed>=TimeSpan.FromSeconds(12));Assert.Equal(2,brain.Calls);Assert.Equal("ready",(await service.GetAsync(chat)).Turns.Single().State);
 });

 [PostgreSqlFact]public Task Heartbeat_renews_during_a_model_request_without_streamed_text_and_stops_after_completion()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var turn=Guid.NewGuid();Guid chat=Guid.Empty;DateTime renewed=default;
  var brain=new LeaseBrain(async(call,token)=>{
   if(call==1){
    await f.Sql.ExecuteAsync("UPDATE agent_turns SET created_at=clock_timestamp()-interval '10 minutes',deadline=clock_timestamp()+interval '28 seconds' WHERE id=@turn",new{turn});
    await Task.Delay(TimeSpan.FromSeconds(22),token);
    renewed=await f.Sql.ExecuteScalarAsync<DateTime>("SELECT deadline FROM agent_turns WHERE id=@turn",new{turn});Assert.True(renewed>DateTime.UtcNow.AddSeconds(90));
    Assert.Equal("running",(await f.Agent.GetAsync(chat)).Turns.Single().State);
   }
   return new("已核对，没有修改业务。");
  });
  var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));chat=await service.CreateAsync();await service.SendAsync(chat,turn,"长时间核对");
  Assert.Equal("ready",(await service.GetAsync(chat)).Turns.Single().State);
  var actor=await f.Workspace.MeAsync();Assert.False(await f.Db.RunBusinessAsync(db=>db.RenewAgentTurnAsync(actor,chat,turn,120)));
  Assert.Equal(renewed,await f.Sql.ExecuteScalarAsync<DateTime>("SELECT deadline FROM agent_turns WHERE id=@turn",new{turn}));
 });

 [PostgreSqlFact]public Task A_stalled_request_times_out_and_preserves_observation_without_committing_an_answer()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await SetRequestLimit(f,10);var brain=new LeaseBrain(async(_,token)=>{await Task.Delay(Timeout.InfiniteTimeSpan,token);return new("不可到达");});
  var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await service.CreateAsync();var turn=Guid.NewGuid();await service.SendAsync(chat,turn,"查询");
  var view=await service.GetAsync(chat);Assert.Equal("failed",view.Turns.Single().State);Assert.Contains("这次没等到结果",view.Turns.Single().Error);Assert.Empty(view.Turns.Single().Answer);Assert.Equal(1,brain.Calls);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM model_observations WHERE turn_id=@turn AND status='timeout'",new{turn}));Assert.DoesNotContain(view.Events,e=>e.Kind=="completed");
 });

 [PostgreSqlFact]public Task User_stop_invalidates_a_prepared_proposal_without_saving_business_records()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);using var cancel=new CancellationTokenSource();var chat=await f.Agent.CreateAsync();
  await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价",cancel.Token,progress:e=>{if(e.Kind=="proposal")cancel.Cancel();return Task.CompletedTask;});
  var view=await f.Agent.GetAsync(chat);Assert.Equal("failed",view.Turns.Single().State);Assert.Equal("这轮已取消，之前的记录还在。",view.Turns.Single().Error);Assert.Equal("superseded",view.Proposals.Single().State);Assert.Null(view.Proposals.Single().ResultId);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact]public Task Expired_lease_is_recovered_and_cannot_be_revived_by_a_late_model_response()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);Guid chat=Guid.Empty;var turn=Guid.NewGuid();var actor=await f.Workspace.MeAsync();
  var brain=new LeaseBrain(async(_,token)=>{
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET deadline=clock_timestamp()-interval '1 second' WHERE id=@turn",new{turn});
   // 视图先按租约回收后，迟到的续期不能复活回合。
   Assert.Equal("failed",(await f.Agent.GetAsync(chat)).Turns.Single().State);
   Assert.False(await f.Db.RunBusinessAsync(db=>db.RenewAgentTurnAsync(actor,chat,turn,120)));
   return new("迟到的结果不能保存。");
  });
  var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));chat=await service.CreateAsync();await service.SendAsync(chat,turn,"核对");var view=await service.GetAsync(chat);
  Assert.Equal("failed",view.Turns.Single().State);Assert.Empty(view.Turns.Single().Answer);Assert.DoesNotContain(view.Events,e=>e.Kind=="completed");
 });

 [PostgreSqlFact]public Task A_live_turn_can_renew_after_a_short_deadline_stall()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);Guid chat=Guid.Empty;var turn=Guid.NewGuid();var actor=await f.Workspace.MeAsync();
  var brain=new LeaseBrain(async(_,token)=>{
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET deadline=clock_timestamp()-interval '1 second' WHERE id=@turn",new{turn});
   // 心跳仍存活：补续成功后这一轮继续，不因短暂停顿被判死。
   Assert.True(await f.Db.RunBusinessAsync(db=>db.RenewAgentTurnAsync(actor,chat,turn,120)));
   return new("短暂停顿后继续完成。");
  });
  var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));chat=await service.CreateAsync();await service.SendAsync(chat,turn,"核对");var view=await service.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.Contains("短暂停顿后继续完成",view.Turns.Single().Answer);
 });

 [PostgreSqlFact]public Task View_can_defer_recovery_to_a_live_run_without_recovering_its_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);Guid chat=Guid.Empty;var turn=Guid.NewGuid();var actor=await f.Workspace.MeAsync();
  var brain=new LeaseBrain(async(_,token)=>{
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET deadline=clock_timestamp()-interval '1 second' WHERE id=@turn",new{turn});
   Assert.Equal("running",(await f.Agent.GetAsync(chat,recoverExpired:false)).Turns.Single().State);
   Assert.True(await f.Db.RunBusinessAsync(db=>db.RenewAgentTurnAsync(actor,chat,turn,120)));
   return new("延后回收后继续完成。");
  });
  var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));chat=await service.CreateAsync();await service.SendAsync(chat,turn,"核对");var view=await service.GetAsync(chat);
  Assert.Equal("ready",view.Turns.Single().State);Assert.Contains("延后回收后继续完成",view.Turns.Single().Answer);
 });

 sealed class LeaseBrain(Func<int,CancellationToken,Task<AgentModelReply>> reply):IAgentModel
 {
  public int Calls,SummaryCalls;public Func<CancellationToken,Task<AgentModelReply>>? Summary=null;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>reply(++Calls,token);
  public Task<AgentModelReply> SummarizeAsync(ModelConnection c,IReadOnlyList<object> messages,CancellationToken token){SummaryCalls++;return Summary!(token);}
 }
}
