using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentScheduleCalculatorTests
{
 static DateTime Utc(string value)=>DateTime.Parse(value,null,System.Globalization.DateTimeStyles.AdjustToUniversal|System.Globalization.DateTimeStyles.AssumeUniversal);
 [Fact]public void Weekdays_skip_weekend_and_never_repeat_boundary(){var s=new AgentSchedule{Frequency="weekdays",StartDate=new(2026,10,16),Time=new(9,0)};Assert.Equal(Utc("2026-10-19T01:00Z"),AgentScheduleCalculator.NextOccurrences(s,Utc("2026-10-16T01:00Z"))[0]);}
 [Fact]public void Monthly_31_skips_missing_dates(){var s=new AgentSchedule{Frequency="monthly",MonthDay=31,StartDate=new(2026,1,1),TimeZone="UTC"};Assert.Equal(new[]{"2026-01-31","2026-03-31","2026-05-31"},AgentScheduleCalculator.NextOccurrences(s,Utc("2026-01-01")).Select(d=>d.ToString("yyyy-MM-dd")));}
 [Fact]public void Once_requires_full_date_and_is_exhausted_after_firing(){var s=new AgentSchedule{Frequency="once",StartDate=new(2026,11,2),Time=new(8,30)};var due=Utc("2026-11-02T00:30Z");Assert.Equal(due,Assert.Single(AgentScheduleCalculator.NextOccurrences(s,due.AddTicks(-1))));Assert.Empty(AgentScheduleCalculator.NextOccurrences(s,due));}
 [Fact]public void Fixed_intervals_keep_anchor_and_jump_over_missed_occurrences(){var s=new AgentSchedule{Frequency="interval",StartDate=new(2026,1,1),TimeZone="UTC",Time=new(0,0),IntervalMinutes=90};Assert.Equal(Utc("2026-10-16T12:00Z"),AgentScheduleCalculator.NextOccurrences(s,Utc("2026-10-16T11:37Z"))[0]);}
 [Fact]public void Dst_gap_is_skipped_and_fall_overlap_fires_only_once(){var s=new AgentSchedule{StartDate=new(2026,3,7),TimeZone="America/New_York",Time=new(2,30)};Assert.Equal(Utc("2026-03-09T06:30Z"),AgentScheduleCalculator.NextOccurrences(s,Utc("2026-03-07T08:00Z"))[0]);s.StartDate=new(2026,10,31);s.Time=new(1,30);var first=AgentScheduleCalculator.NextOccurrences(s,Utc("2026-11-01T04:00Z"))[0];Assert.Equal(Utc("2026-11-01T05:30Z"),first);Assert.Equal(Utc("2026-11-02T06:30Z"),AgentScheduleCalculator.NextOccurrences(s,first)[0]);}
 [Theory][InlineData("cron")][InlineData("")][InlineData("holidays")]public void Unsupported_rules_are_rejected(string frequency)=>Assert.Throws<RuleViolation>(()=>AgentScheduleCalculator.Validate(new(){Frequency=frequency}));
 [Fact]public void Weekly_validates_days_and_zone(){Assert.Throws<RuleViolation>(()=>AgentScheduleCalculator.Validate(new(){Frequency="weekly",Weekdays=[]}));Assert.Throws<RuleViolation>(()=>AgentScheduleCalculator.Validate(new(){TimeZone="invalid"}));}
 [Fact]public void Upcoming_hides_arrangements_no_view_can_render(){var gap=new AgentSchedule{Frequency="interval",TimeZone="America/New_York",StartDate=new(2026,3,8),Time=new(2,30)};Assert.Throws<RuleViolation>(()=>AgentScheduleCalculator.NextOccurrences(gap,DateTime.UtcNow));Assert.Empty(AgentScheduleCalculator.Upcoming(gap));Assert.Empty(AgentScheduleCalculator.Upcoming(new(){Frequency="cron"}));Assert.NotEmpty(AgentScheduleCalculator.Upcoming(new(){StartDate=new(2026,3,8),TimeZone="America/New_York",Time=new(2,30)}));}
}

public sealed partial class AgentConversationTests
{
 static AgentScheduledTaskDraft AutomationDraft()=>new(){Name="交付检查",Prompt="检查当前需要交付的订单，仅整理结果。",Schedule=new(){StartDate=DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1)}};
 static async Task<Guid> SaveAutomation(AgentScheduledTaskService service,AgentScheduledTaskDraft? d=null){d??=AutomationDraft();return await service.SaveAsync(d,(await service.PrepareAsync(d)).Hash);}
 sealed class ScheduledTestUser(IUnitOfWork database,Guid run,Guid lease):ITransactionalCurrentUser
 {
  public bool IsAutomation=>true;
  public Task<Guid> GetIdAsync()=>database.RunAsync(db=>db.ScheduledRunUserAsync(run,lease));
  public async Task ValidateWithinAsync(IWorkspace db)=>await db.ScheduledRunUserAsync(run,lease);
 }
 [PostgreSqlFact]public Task Automation_claims_are_unique_manual_retries_are_idempotent_and_history_survives_delete()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var id=await SaveAutomation(service);
  await f.Sql.ExecuteAsync("UPDATE agent_scheduled_tasks SET next_run_at=now()-interval '1 second' WHERE id=@id",new{id});
  var claims=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>f.Db.RunBusinessAsync(db=>db.EnqueueDueScheduleAsync())));Assert.Equal(1,claims.Count(v=>v));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_scheduled_runs"));var lease=Guid.NewGuid();var r=await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(lease));Assert.NotNull(r);
  Assert.Null(await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(Guid.NewGuid())));
  await f.Db.RunBusinessAsync(async db=>{await db.CompleteScheduledRunAsync(r.Id,lease,"test failure");return true;});
  var key=Guid.NewGuid();var first=await service.RunNowAsync(id,key);Assert.Equal(first,await service.RunNowAsync(id,key));await Assert.ThrowsAsync<RuleViolation>(()=>service.RunNowAsync(id,Guid.NewGuid()));
  await service.DeleteAsync(id,1);Assert.Empty((await service.PageAsync(new())).Items);Assert.Equal(2,(await service.RunsAsync(new(),unread:false)).Total);Assert.Equal("cancelled",(await service.GetRunAsync(first)).State);
 });
 [PostgreSqlFact]public Task Automation_run_uses_private_context_pending_blocks_next_run_and_read_is_not_approval()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var id=await SaveAutomation(service);
  var source=await f.Agent.CreateAsync();await f.Agent.SendAsync(source,Guid.NewGuid(),"准备报价");var sourceProposal=Assert.Single((await f.Agent.GetAsync(source)).Proposals);
  var run=await service.RunNowAsync(id,Guid.NewGuid());var lease=Guid.NewGuid();var r=(await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(lease)))!;
  var agent=new AgentService(new ScheduledTestUser(f.Db,run,lease),f.Db,new ProposalRequestModel(f.Model));await agent.SendAsync(r.ConversationId!.Value,r.TurnId!.Value,"准备报价");
  await f.Db.RunBusinessAsync(async db=>{await db.CompleteScheduledRunAsync(run,lease);return true;});Assert.Equal("awaiting_confirmation",(await service.GetRunAsync(run)).State);
  Assert.Equal("pending",Assert.Single((await f.Agent.GetAsync(source)).Proposals).State);Assert.Single(await f.Agent.ListAsync());
  var inbox=new BusinessInboxService(new FixedUser(f.User),f.Db);var notification=Assert.Single((await inbox.PageAsync(new())).Items,i=>i.Source=="scheduled");Assert.Contains("view=runs",notification.Url);
  await inbox.MarkReadAsync(run,"scheduled");Assert.NotNull((await service.GetRunAsync(run)).ReadAt);Assert.Equal("awaiting_confirmation",(await service.GetRunAsync(run)).State);await Assert.ThrowsAsync<RuleViolation>(()=>service.RunNowAsync(id,Guid.NewGuid()));
  var p=Assert.Single((await f.Agent.GetAsync(r.ConversationId.Value)).Proposals);await f.Agent.ConfirmAsync(r.ConversationId.Value,p.Id,p.Hash);await f.Db.RunBusinessAsync(async db=>{await db.RecoverScheduledRunsAsync();return true;});
  Assert.Equal("succeeded",(await service.GetRunAsync(run)).State);Assert.Null((await service.GetRunAsync(run)).ReadAt);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Automation_authorization_rechecks_account_and_revision_but_pause_does_not_stop_active_run()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var d=AutomationDraft();await SaveAutomation(service,d);var run=await service.RunNowAsync(d.Id,Guid.NewGuid());var lease=Guid.NewGuid();await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(lease));
  await service.SetEnabledAsync(d.Id,1,false);Assert.Equal(f.User,await f.Db.RunAsync(db=>db.ScheduledRunUserAsync(run,lease)));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunAsync(db=>db.ScheduledRunUserAsync(run,Guid.NewGuid())));
  await f.Sql.ExecuteAsync("UPDATE users SET active=false WHERE id=@id",new{id=f.User});await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunAsync(db=>db.ScheduledRunUserAsync(run,lease)));await f.Sql.ExecuteAsync("UPDATE users SET active=true WHERE id=@id",new{id=f.User});
  d.Version=2;d.Prompt="修改未来安排";await SaveAutomation(service,d);await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunAsync(db=>db.ScheduledRunUserAsync(run,lease)));
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(d,"stale"));
 });
 [PostgreSqlFact]public Task Automation_missed_once_and_overlap_are_records_without_replaying_business_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var d=AutomationDraft();d.Schedule.Frequency="once";await SaveAutomation(service,d);
  await f.Sql.ExecuteAsync("UPDATE agent_scheduled_tasks SET next_run_at=now()-interval '10 minutes',schedule_json=@schedule WHERE id=@id",new{id=d.Id,schedule=JsonSerializer.Serialize(d.Schedule with{StartDate=DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)})});
  await f.Db.RunBusinessAsync(db=>db.EnqueueDueScheduleAsync());var r=Assert.Single((await service.RunsAsync(new(),unread:false)).Items);Assert.Equal("missed",r.State);Assert.Null(r.ConversationId);var t=Assert.Single((await service.PageAsync(new())).Items);Assert.False(t.Enabled);Assert.Null(t.NextRunAt);
  var second=await SaveAutomation(service);await service.RunNowAsync(second,Guid.NewGuid());await f.Sql.ExecuteAsync("UPDATE agent_scheduled_tasks SET next_run_at=now()-interval '1 second' WHERE id=@id",new{id=second});
  var due=await f.Sql.ExecuteScalarAsync<DateTime>("SELECT next_run_at FROM agent_scheduled_tasks WHERE id=@id",new{id=second});
  await f.Db.RunBusinessAsync(db=>db.EnqueueDueScheduleAsync());
  // An occurrence that was still open at its due time is left alone rather than burned: no skipped
  // record is written and next_run_at stays due, so the next tick delivers it.
  Assert.DoesNotContain((await service.RunsAsync(new(),second,false)).Items,x=>x.State=="skipped");
  Assert.Equal(due,await f.Sql.ExecuteScalarAsync<DateTime>("SELECT next_run_at FROM agent_scheduled_tasks WHERE id=@id",new{id=second}));
 });
 [PostgreSqlFact]public Task Automation_chat_proposal_uses_existing_confirmation_and_background_cannot_create_nested_tasks()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var draft=AutomationDraft();var args=new{id=(Guid?)null,version=0,name=draft.Name,prompt=draft.Prompt,schedule=new{frequency="daily",timeZone="Asia/Shanghai",startDate=draft.Schedule.StartDate.ToString("yyyy-MM-dd"),time="09:00:00",weekdays=new[]{1},monthDay=1,intervalMinutes=60},enabled=true,confirmationMode="manual",notificationPolicy="all",contextSnapshot=""};
  var model=new ProposalRequestModel(new OperationSequenceBrain(("prepare_automation_task",args)));var agent=new AgentService(new FixedUser(f.User),f.Db,model);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"每天九点检查交付");var checkedView=await agent.GetAsync(chat);Assert.True(checkedView.Proposals.Count>0,JsonSerializer.Serialize(await f.Db.RunAsync(async db=>await db.AgentToolResultsAsync(await db.ActorAsync(f.User),checkedView.Turns[0].Id,true)),new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}));var p=Assert.Single(checkedView.Proposals);Assert.Equal("automation",p.Kind);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_scheduled_tasks"));
  await agent.ConfirmAsync(chat,p.Id,p.Hash);var id=Assert.Single((await new AgentScheduledTaskService(new FixedUser(f.User),f.Db).PageAsync(new())).Items).Id;
  var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var run=await service.RunNowAsync(id,Guid.NewGuid());var lease=Guid.NewGuid();var r=(await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(lease)))!;
  var nested=new AgentService(new ScheduledTestUser(f.Db,run,lease),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("prepare_automation_task",args))));await nested.SendAsync(r.ConversationId!.Value,r.TurnId!.Value,"创建嵌套任务");Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_scheduled_tasks"));Assert.Empty((await f.Agent.GetAsync(r.ConversationId.Value)).Proposals);
 });
 [PostgreSqlFact]public Task Automation_recovery_reconciles_saved_receipts_without_reexecuting_and_does_not_consume_chat_quota()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var draft=AutomationDraft();draft.ConfirmationMode="automatic";await SaveAutomation(service,draft);
  var run=await service.RunNowAsync(draft.Id,Guid.NewGuid());var lease=Guid.NewGuid();var r=(await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(lease)))!;
  var agent=new AgentService(new ScheduledTestUser(f.Db,run,lease),f.Db,new ProposalRequestModel(f.Model));await agent.SendAsync(r.ConversationId!.Value,r.TurnId!.Value,"准备并保存报价");Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await f.Sql.ExecuteAsync("UPDATE agent_scheduled_runs SET lease_until=now()-interval '1 second' WHERE id=@run",new{run});
  await f.Db.RunBusinessAsync(async db=>{await db.RecoverScheduledRunsAsync();return true;});Assert.Equal("succeeded",(await service.GetRunAsync(run)).State);Assert.Null(await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(Guid.NewGuid())));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await f.Sql.ExecuteAsync("INSERT INTO agent_conversations(id,company_id,owner_id,title,security_stamp,origin) SELECT gen_random_uuid(),company_id,owner_id,'历史自动化任务','','scheduled' FROM agent_conversations CROSS JOIN generate_series(1,105) WHERE id=@Id",new{Id=r.ConversationId});await f.Agent.CreateAsync();Assert.Single(await f.Agent.ListAsync());
 });
 [PostgreSqlFact]public Task Automation_expired_confirmation_remains_failed_after_view_recovery_and_other_users_cannot_read_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var id=await SaveAutomation(service);var run=await service.RunNowAsync(id,Guid.NewGuid());var lease=Guid.NewGuid();var r=(await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(lease)))!;
  await new AgentService(new ScheduledTestUser(f.Db,run,lease),f.Db,new ProposalRequestModel(f.Model)).SendAsync(r.ConversationId!.Value,r.TurnId!.Value,"准备报价");await f.Db.RunBusinessAsync(async db=>{await db.CompleteScheduledRunAsync(run,lease);return true;});
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET expires_at=now()-interval '1 second' WHERE conversation_id=@Id",new{Id=r.ConversationId});await f.Agent.GetAsync(r.ConversationId.Value);await f.Db.RunBusinessAsync(async db=>{await db.RecoverScheduledRunsAsync();return true;});Assert.Equal("failed",(await service.GetRunAsync(run)).State);
  var user=new UserEdit{Login="automation-other",Name="其他用户",Password="long-test-password",Roles=[]};await f.Workspace.SaveUserAsync(user);var other=new AgentScheduledTaskService(new FixedUser(user.Id),f.Db);await Assert.ThrowsAsync<RuleViolation>(()=>other.GetRunAsync(run));Assert.Empty((await other.RunsAsync(new(),unread:false)).Items);await Assert.ThrowsAsync<RuleViolation>(()=>other.RunNowAsync(id,Guid.NewGuid()));
 });
 [PostgreSqlFact]public Task Automation_and_interactive_turns_share_database_admission()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var first=await f.Agent.CreateAsync();var second=await f.Agent.CreateAsync();var third=await f.Agent.CreateAsync();
  async Task Start(Guid chat)=>await f.Db.RunBusinessAsync(async db=>{var a=await db.ActorAsync(f.User);await db.StartAgentTurnAsync(a,new(){Id=Guid.NewGuid(),ConversationId=chat,AuthorId=f.User,ExecutorUserId=f.User,Input="占用并发槽",PolicyJson="{}"},120);return true;});
  await Task.WhenAll(Start(first),Start(second));await Assert.ThrowsAsync<RuleViolation>(()=>Start(third));
  var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var id=await SaveAutomation(service);await service.RunNowAsync(id,Guid.NewGuid());Assert.Null(await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(Guid.NewGuid())));
 });
 [PostgreSqlFact]public Task Automation_a_ready_turn_without_workspace_evidence_is_not_a_success()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var id=await SaveAutomation(service);
  async Task<(Guid run,Guid lease,Guid turn)> Finish(string answer,string? receipt=null)
  {
   var run=await service.RunNowAsync(id,Guid.NewGuid());var lease=Guid.NewGuid();var claimed=(await f.Db.RunBusinessAsync(db=>db.ClaimScheduledRunAsync(lease)))!;
   // A claim only reserves the identifiers; the turn itself is opened when the run executes.
   await f.Db.RunBusinessAsync(async db=>{var a=await db.ActorAsync(f.User);await db.StartAgentTurnAsync(a,new(){Id=claimed.TurnId!.Value,ConversationId=claimed.ConversationId!.Value,AuthorId=claimed.OwnerId,ExecutorUserId=claimed.OwnerId,Input=claimed.Prompt,PolicyJson="{}"},120);return true;});
   if(receipt is not null)await f.Sql.ExecuteAsync("INSERT INTO agent_tool_results(company_id,turn_id,round,tool,arguments,result,outline_json) VALUES(@company,@turn,1,@tool,'{}',@result,@outline)",new{company=claimed.CompanyId,turn=claimed.TurnId,tool=receipt,result="{\"status\":\"completed\"}",outline="{\"status\":\"completed\"}"});
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='ready',answer=@answer,deadline=now()-interval '1 second' WHERE id=@id",new{answer,id=claimed.TurnId});
   await f.Db.RunBusinessAsync(async db=>{await db.CompleteScheduledRunAsync(run,lease);return true;});return (run,lease,claimed.TurnId!.Value);
  }
  // The model answered with intent and never read the workspace: the turn is ready, so the old rule called it done.
  var empty=await service.GetRunAsync((await Finish("我来统计待交付订单的情况。")).run);Assert.Equal("failed",empty.State);Assert.Contains("没有查证",empty.Summary);
  Assert.Equal("succeeded",(await service.GetRunAsync((await Finish("待交付订单 3 笔。","search_orders")).run)).State);
 });
}
