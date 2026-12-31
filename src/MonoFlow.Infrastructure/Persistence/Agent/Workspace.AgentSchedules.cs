using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 const string ScheduleOwner="company_id=@CompanyId AND owner_id=@Id";
 async Task CheckAgentAdmissionAsync(Actor a,Guid conversation)
 {
  await LockSalesAsync(a.CompanyId);
  var active=await One<long>("""
   SELECT count(*) FROM (
    SELECT conversation_id FROM agent_turns WHERE company_id=@CompanyId AND author_id=@Id AND state='running' AND deadline>clock_timestamp()
    UNION SELECT conversation_id FROM agent_scheduled_runs WHERE company_id=@CompanyId AND owner_id=@Id AND state='running' AND lease_until>clock_timestamp()
   ) active WHERE conversation_id<>@conversation
   """,new{a.CompanyId,a.Id,conversation});
  if(active>=2)throw new RuleViolation("已有两个会话正在处理，请等待一个完成或停止后再发送。","agent_busy");
 }
 public Task<AgentScheduledTask?> ScheduledTaskAsync(Actor a,Guid id)=>One<AgentScheduledTask>("SELECT * FROM agent_scheduled_tasks WHERE "+ScheduleOwner+" AND id=@task AND deleted_at IS NULL",new{a.CompanyId,a.Id,task=id});
 public async Task SaveScheduledTaskAsync(Actor a,AgentScheduledTaskDraft d,DateTime? next)
 {
  var args=new{a.CompanyId,owner=a.Id,d.Id,d.Version,d.Name,d.Prompt,d.OriginalInput,schedule=JsonSerializer.Serialize(d.Schedule),d.Enabled,next,d.ConfirmationMode,d.NotificationPolicy,d.SourceConversationId,d.ContextSnapshot};
  if(d.Version==0)await Execute("INSERT INTO agent_scheduled_tasks(id,company_id,owner_id,name,prompt,original_input,schedule_json,enabled,next_run_at,confirmation_mode,notification_policy,source_conversation_id,context_snapshot) VALUES(@Id,@CompanyId,@owner,@Name,@Prompt,@OriginalInput,@schedule,@Enabled,@next,@ConfirmationMode,@NotificationPolicy,@SourceConversationId,@ContextSnapshot)",args);
  else Changed(await Execute("UPDATE agent_scheduled_tasks SET name=@Name,prompt=@Prompt,original_input=@OriginalInput,schedule_json=@schedule,enabled=@Enabled,next_run_at=@next,confirmation_mode=@ConfirmationMode,notification_policy=@NotificationPolicy,source_conversation_id=@SourceConversationId,context_snapshot=@ContextSnapshot,version=version+1,authorized_revision=authorized_revision+1,updated_at=now() WHERE company_id=@CompanyId AND owner_id=@owner AND id=@Id AND version=@Version AND deleted_at IS NULL",args));
  await Audit(a,"agent.schedule.save",d.Id,"保存自动化任务安排");
 }
 public Task<PageResult<AgentScheduledTaskOption>> ScheduledTaskOptionsAsync(Actor a,ListQuery query)=>PageAsync<AgentScheduledTaskOption>("id,name","FROM agent_scheduled_tasks",ScheduleOwner+" AND deleted_at IS NULL AND name ILIKE @pattern ESCAPE '!'","name,id",new{a.CompanyId,a.Id,pattern=Pattern(query.Search)},query);
 public async Task<PageResult<AgentScheduledTask>> ScheduledTasksAsync(Actor a,ListQuery q)
 {
  var args=new{a.CompanyId,a.Id,pattern=Pattern(q.Search),offset=(q.Page-1)*q.PageSize,q.PageSize};
  var filter=" FROM agent_scheduled_tasks WHERE "+ScheduleOwner+" AND deleted_at IS NULL AND (name ILIKE @pattern OR prompt ILIKE @pattern)";
  return new(await Query<AgentScheduledTask>("SELECT *,coalesce((SELECT state FROM agent_scheduled_runs r WHERE r.company_id=agent_scheduled_tasks.company_id AND r.task_id=agent_scheduled_tasks.id ORDER BY scheduled_for DESC,id DESC LIMIT 1),'') last_state"+filter+" ORDER BY created_at DESC,id LIMIT @PageSize OFFSET @offset",args),await One<long>("SELECT count(*)"+filter,args),q.Page,q.PageSize);
 }
 public async Task<PageResult<AgentScheduledRun>> ScheduledRunsAsync(Actor a,ListQuery q,Guid? task,bool unread)
 {
  var args=new{a.CompanyId,a.Id,task,unread,pattern=Pattern(q.Search),offset=(q.Page-1)*q.PageSize,q.PageSize};
  var filter=" FROM agent_scheduled_runs WHERE "+ScheduleOwner+" AND (@task::uuid IS NULL OR task_id=@task) AND (NOT @unread OR read_at IS NULL AND dismissed_at IS NULL AND state NOT IN ('skipped','queued','running') AND (notification_policy='all' OR state IN ('awaiting_confirmation','failed','missed'))) AND name ILIKE @pattern";
  return new(await Query<AgentScheduledRun>("SELECT *"+filter+" ORDER BY scheduled_for DESC,id DESC LIMIT @PageSize OFFSET @offset",args),await One<long>("SELECT count(*)"+filter,args),q.Page,q.PageSize);
 }
 public async Task SetScheduledTaskEnabledAsync(Actor a,Guid id,long version,bool enabled,DateTime? next)
 {
  Changed(await Execute("UPDATE agent_scheduled_tasks SET enabled=@enabled,next_run_at=@next,version=version+1,updated_at=now() WHERE "+ScheduleOwner+" AND id=@task AND version=@version AND deleted_at IS NULL",new{a.CompanyId,a.Id,task=id,version,enabled,next}));
  if(!enabled)await Execute("UPDATE agent_scheduled_runs SET state='cancelled',finished_at=now(),summary='计划已暂停，取消尚未启动的执行' WHERE company_id=@CompanyId AND task_id=@task AND state='queued' AND trigger='scheduled'",new{a.CompanyId,task=id});
  await Audit(a,"agent.schedule.toggle",id,enabled?"启用自动化任务":"暂停后续自动化任务");
 }
 public async Task DeleteScheduledTaskAsync(Actor a,Guid id,long version)
 {
  Changed(await Execute("UPDATE agent_scheduled_tasks SET deleted_at=now(),enabled=false,version=version+1,authorized_revision=authorized_revision+1 WHERE "+ScheduleOwner+" AND id=@task AND version=@version AND deleted_at IS NULL",new{a.CompanyId,a.Id,task=id,version}));
  await Execute("UPDATE agent_scheduled_runs SET state='cancelled',finished_at=now(),summary='任务已删除，取消尚未启动的执行' WHERE company_id=@CompanyId AND task_id=@task AND state='queued'",new{a.CompanyId,task=id});await Audit(a,"agent.schedule.delete",id,"删除自动化任务，保留执行记录");
 }
 public async Task SetScheduledWeixinSuccessAsync(Actor a,Guid id,bool enabled)
 {
  Changed(await Execute("UPDATE agent_scheduled_tasks SET notify_weixin_success=@enabled WHERE "+ScheduleOwner+" AND id=@task AND deleted_at IS NULL",new{a.CompanyId,a.Id,task=id,enabled}));
  await Audit(a,"agent.schedule.weixin",id,enabled?"订阅微信正常结果":"关闭微信正常结果通知");
 }
 public async Task<Guid> QueueScheduledRunAsync(Actor a,Guid id,Guid key,string trigger="manual")
 {
  if(key==Guid.Empty||trigger is not ("manual" or "trial"))throw new RuleViolation("执行请求无效。");
  var t=await ScheduledTaskAsync(a,id)??throw new RuleViolation("任务不存在。");var occurrence=trigger+"/"+key;
  var old=await One<Guid?>("SELECT id FROM agent_scheduled_runs WHERE company_id=@CompanyId AND task_id=@id AND occurrence_key=@occurrence",new{a.CompanyId,id,occurrence});if(old.HasValue)return old.Value;
  if(await ActiveSchedule(t))throw new RuleViolation("该任务正在执行或等待确认，请先处理当前记录。");
  var run=await InsertScheduleRun(t,occurrence,trigger,DateTime.UtcNow,"queued");await Audit(a,"agent.schedule.run",id,"请求立即执行自动化任务");return run;
 }
 Task<bool> ActiveSchedule(AgentScheduledTask t)=>One<bool>("SELECT EXISTS(SELECT 1 FROM agent_scheduled_runs WHERE company_id=@CompanyId AND task_id=@Id AND state IN ('queued','running','awaiting_confirmation'))",t);
 async Task<Guid> InsertScheduleRun(AgentScheduledTask t,string occurrence,string trigger,DateTime due,string state)
 {
  var id=Guid.NewGuid();await Execute("""
   INSERT INTO agent_scheduled_runs(id,company_id,owner_id,task_id,task_version,trigger,occurrence_key,scheduled_for,state,name,prompt,context_snapshot,confirmation_mode,notification_policy,authorized_revision,finished_at,summary)
   VALUES(@run,@CompanyId,@OwnerId,@Id,@Version,@trigger,@occurrence,@due,@state,@Name,@Prompt,@ContextSnapshot,@ConfirmationMode,@NotificationPolicy,@AuthorizedRevision,CASE WHEN @state='queued' THEN NULL ELSE now() END,CASE WHEN @state='missed' THEN '错过执行时间，请手动决定是否补跑' WHEN @state='skipped' THEN '上一轮未结束，已跳过本次' ELSE '' END)
   ON CONFLICT(company_id,task_id,occurrence_key) DO NOTHING
   """,new{run=id,t.CompanyId,t.OwnerId,t.Id,t.Version,trigger,occurrence,due,state,t.Name,t.Prompt,t.ContextSnapshot,t.ConfirmationMode,t.NotificationPolicy,t.AuthorizedRevision});
  if(state=="missed")await QueueScheduledWeixinNotificationAsync(id,t.OwnerId,state);
  return id;
 }
 public async Task ReadScheduledRunAsync(Actor a,Guid id,bool dismiss)
 {
  Changed(await Execute("UPDATE agent_scheduled_runs SET "+(dismiss?"dismissed_at=coalesce(dismissed_at,now())":"read_at=coalesce(read_at,now())")+" WHERE "+ScheduleOwner+" AND id=@run",new{a.CompanyId,a.Id,run=id}));
 }
 public Task<AgentScheduledRun?> ScheduledRunAsync(Actor a,Guid id)=>One<AgentScheduledRun>("SELECT * FROM agent_scheduled_runs WHERE "+ScheduleOwner+" AND id=@run",new{a.CompanyId,a.Id,run=id});
 public async Task SkipScheduledRunAsync(Actor a,Guid id)
 {
  var r=await One<AgentScheduledRun>("SELECT * FROM agent_scheduled_runs WHERE "+ScheduleOwner+" AND id=@run AND state='awaiting_confirmation' FOR UPDATE",new{a.CompanyId,a.Id,run=id})??throw new RuleViolation("记录已变化，请刷新。");
  if(r.ConversationId is Guid conversation){if((await AgentTurnsAsync(a,conversation)).Any(t=>t.State=="running"))throw new RuleViolation("本轮正在处理，请稍后重试。");await SupersedeAgentProposalsAsync(a,conversation);}
  await Execute("UPDATE agent_scheduled_runs SET state='cancelled',finished_at=now(),summary='已跳过待确认事项' WHERE id=@id",new{id});await Audit(a,"agent.schedule.skip",id,"跳过本次待确认事项");
 }
 public async Task<bool> EnqueueDueScheduleAsync()
 {
  // A task whose previous occurrence is still queued, running or waiting for confirmation is passed over rather
  // than consumed: its next_run_at stays put, so the occurrence runs when the block clears instead of being recorded as skipped and lost.
  var candidate=await One<AgentScheduledTask>("SELECT s.* FROM agent_scheduled_tasks s WHERE enabled AND deleted_at IS NULL AND next_run_at<=now() AND NOT EXISTS(SELECT 1 FROM agent_scheduled_runs r WHERE r.company_id=s.company_id AND r.task_id=s.id AND r.state IN ('queued','running','awaiting_confirmation')) ORDER BY s.next_run_at,s.id LIMIT 1");if(candidate is null)return false;
  await LockSalesAsync(candidate.CompanyId);
  var t=await One<AgentScheduledTask>("SELECT * FROM agent_scheduled_tasks WHERE id=@Id AND enabled AND deleted_at IS NULL AND next_run_at<=now() FOR UPDATE SKIP LOCKED",candidate);if(t is null)return false;
  var due=t.NextRunAt!.Value;var now=DateTime.UtcNow;
  // The five-minute rule is meant for a worker that was simply down. When the delay was caused by an occurrence that
  // was still open at this due time, running late still delivers what the user delegated, so enqueue it anyway.
  var delayed=await One<bool>("SELECT EXISTS(SELECT 1 FROM agent_scheduled_runs WHERE company_id=@CompanyId AND task_id=@Id AND scheduled_for<@due AND finished_at>@due)",new{t.CompanyId,t.Id,due});
  var state=delayed||due>now.AddMinutes(-5)?"queued":"missed";
  await InsertScheduleRun(t,"scheduled/"+due.ToUniversalTime().Ticks,"scheduled",due,state);
  var next=AgentScheduleCalculator.NextOccurrences(JsonSerializer.Deserialize<AgentSchedule>(t.ScheduleJson)!,now).FirstOrDefault();
  await Execute("UPDATE agent_scheduled_tasks SET next_run_at=@next,enabled=CASE WHEN @next::timestamptz IS NULL THEN false ELSE enabled END WHERE id=@Id",new{t.Id,next=next==default?(DateTime?)null:next});return true;
 }
 public async Task<AgentScheduledRun?> ClaimScheduledRunAsync(Guid lease)
 {
  // Leave a slot for interactive work; all starts also check the shared database count.
  var r=await One<AgentScheduledRun>("""
   SELECT r.* FROM agent_scheduled_runs r WHERE state='queued'
   AND NOT EXISTS(SELECT 1 FROM agent_turns t WHERE t.author_id=r.owner_id AND t.state='running' AND t.deadline>now())
   AND NOT EXISTS(SELECT 1 FROM agent_scheduled_runs x WHERE x.owner_id=r.owner_id AND x.state='running')
   ORDER BY r.scheduled_for,r.id LIMIT 1
   """);if(r is null)return null;await LockSalesAsync(r.CompanyId);
  r=await One<AgentScheduledRun>("SELECT * FROM agent_scheduled_runs WHERE id=@Id AND state='queued' FOR UPDATE SKIP LOCKED",r);if(r is null)return null;
  var valid=await One<bool>("SELECT EXISTS(SELECT 1 FROM agent_scheduled_tasks s JOIN users u ON u.company_id=s.company_id AND u.id=s.owner_id WHERE s.id=@TaskId AND s.deleted_at IS NULL AND s.authorized_revision=@AuthorizedRevision AND u.active AND u.deleted_at IS NULL AND u.customer_id IS NULL)",r);
  if(!valid){await Execute("UPDATE agent_scheduled_runs SET state='cancelled',finished_at=now(),summary='任务或账号授权已变化' WHERE id=@Id",r);return null;}
  if(await One<bool>("SELECT EXISTS(SELECT 1 FROM agent_turns WHERE author_id=@OwnerId AND state='running' AND deadline>now()) OR EXISTS(SELECT 1 FROM agent_scheduled_runs WHERE owner_id=@OwnerId AND state='running')",r))return null;
  r.ConversationId=Guid.NewGuid();r.TurnId=Guid.NewGuid();r.LeaseOwner=lease;
  await Execute("INSERT INTO agent_conversations(id,company_id,owner_id,title,title_source,security_stamp,origin,confirmation_mode) VALUES(@ConversationId,@CompanyId,@OwnerId,@Name,'manual','','scheduled',@ConfirmationMode)",r);
  Changed(await Execute("UPDATE agent_scheduled_runs SET state='running',started_at=now(),conversation_id=@ConversationId,turn_id=@TurnId,lease_owner=@LeaseOwner,lease_until=now()+interval '2 minutes',attempts=attempts+1 WHERE id=@Id AND state='queued'",r));r.State="running";return r;
 }
 public async Task<Guid> ScheduledRunUserAsync(Guid id,Guid lease)
 {
  var user=await One<Guid?>("""
   SELECT r.owner_id FROM agent_scheduled_runs r JOIN agent_scheduled_tasks s ON s.company_id=r.company_id AND s.id=r.task_id
   JOIN users u ON u.company_id=r.company_id AND u.id=r.owner_id
   WHERE r.id=@id AND r.lease_owner=@lease AND r.state='running' AND r.lease_until>clock_timestamp()
   AND s.deleted_at IS NULL AND s.authorized_revision=r.authorized_revision AND u.active AND u.deleted_at IS NULL AND u.customer_id IS NULL
   """,new{id,lease});return user??throw new RuleViolation("自动化任务授权已失效。");
 }
 public Task RenewScheduledRunAsync(Guid id,Guid lease)=>Execute("UPDATE agent_scheduled_runs SET lease_until=clock_timestamp()+interval '2 minutes' WHERE id=@id AND lease_owner=@lease AND state='running' AND lease_until>clock_timestamp()",new{id,lease});
 public async Task CompleteScheduledRunAsync(Guid id,Guid lease,string error="")
 {
  var r=await One<AgentScheduledRun>("SELECT * FROM agent_scheduled_runs WHERE id=@id AND lease_owner=@lease AND state='running' FOR UPDATE",new{id,lease});if(r is null)return;
  await ReconcileScheduleRun(r,error);
 }
 async Task ReconcileScheduleRun(AgentScheduledRun r,string error="")
 {
  var t=await One<AgentTurn>("SELECT * FROM agent_turns WHERE company_id=@CompanyId AND conversation_id=@ConversationId AND deleted_at IS NULL ORDER BY created_at DESC,id DESC LIMIT 1",r);
  if(t?.State=="running"&&t.Deadline>DateTime.UtcNow)return;
  var pending=await One<bool>("SELECT EXISTS(SELECT 1 FROM agent_proposals WHERE company_id=@CompanyId AND conversation_id=@ConversationId AND state='pending' AND expires_at>now())",r);
  var expired=t is not null&&await One<bool>("SELECT EXISTS(SELECT 1 FROM agent_proposals WHERE company_id=@CompanyId AND turn_id=@turn AND state IN ('pending','superseded') AND expires_at<=now())",new{r.CompanyId,turn=t.Id});
  var state=t?.State=="ready"&&error.Length==0?(pending?"awaiting_confirmation":expired?"failed":"succeeded"):"failed";
  // Success is earned from evidence, not from a turn that ended in the ready state: a model that
  // describes its intent without ever reading the workspace produced nothing worth reporting.
  var evidence="ok";
  if(state=="succeeded"&&t is not null)evidence=await One<string>("SELECT CASE WHEN count(*)=0 THEN 'none' WHEN bool_or(status IN ('blocked','invalid_arguments','needs_input','conflict','forbidden')) THEN 'rejected' ELSE 'ok' END FROM (SELECT DISTINCT ON(tool) outline_json::jsonb->>'status' status FROM agent_tool_results WHERE company_id=@CompanyId AND turn_id=@turn ORDER BY tool,round DESC) last_results",new{r.CompanyId,turn=t.Id})??"none";
  if(state=="succeeded"&&evidence!="ok")state="failed";
  var summary=state switch{"awaiting_confirmation"=>"有待确认事项，请打开本次对话处理","succeeded"=>"本次处理已结束，打开对话查看结果及实际保存回执",_=>evidence=="none"?"本次执行没有查证任何业务数据，请重试或补充任务描述":expired?"确认已过期，请重新核对并准备":"本次执行未完成，打开对话查看已保存回执及失败原因"};
  if(t is null&&error.Length>0)summary=error[..Math.Min(error.Length,500)];
  if(state!=r.State){
   await Execute("UPDATE agent_scheduled_runs SET state=@state,summary=@summary,finished_at=now(),lease_until=NULL,read_at=NULL,dismissed_at=NULL WHERE id=@Id",new{r.Id,state,summary});
   await QueueScheduledWeixinNotificationAsync(r.Id,r.OwnerId,state);
  }
  // A trial task exists only to run once. Keep it until the run settles: ScheduledRunUserAsync requires the task undeleted, so removing it earlier would revoke the live turn.
  if(r.Trigger=="trial"&&state is "succeeded" or "failed")await Execute("UPDATE agent_scheduled_tasks SET deleted_at=now(),enabled=false WHERE id=@task AND deleted_at IS NULL",new{task=r.TaskId});
 }
 public Task<AgentScheduleRecoveryProgress> RecoverScheduledRunsAsync(AgentScheduleRecoveryProgress? progress=null)
 {
  return RecoverScheduleBatchAsync(progress??new(),(pending,after)=>
   Query<AgentScheduledRun>("SELECT * FROM agent_scheduled_runs WHERE "+
    (pending?"state='awaiting_confirmation'":"state='running' AND lease_until<=now()")+
    " AND (@afterTime::timestamptz IS NULL OR (scheduled_for,id)>(@afterTime::timestamptz,@afterId::uuid)) ORDER BY scheduled_for,id LIMIT 100 FOR UPDATE SKIP LOCKED",
    new{afterTime=after?.ScheduledFor,afterId=after?.Id}),r=>ReconcileScheduleRun(r));
 }
 // Separate quotas prevent waiting approvals from blocking expired leases; cursors also visit unchanged rows fairly.
 internal static async Task<AgentScheduleRecoveryProgress> RecoverScheduleBatchAsync(AgentScheduleRecoveryProgress progress,
  Func<bool,AgentScheduleRecoveryCursor?,Task<IReadOnlyList<AgentScheduledRun>>> read,Func<AgentScheduledRun,Task> reconcile)
 {
  async Task<AgentScheduleRecoveryCursor?> Batch(bool pending,AgentScheduleRecoveryCursor? after)
  {
   var rows=await read(pending,after);
   foreach(var row in rows)await reconcile(row);
   return rows.Count==100?new(rows[^1].ScheduledFor,rows[^1].Id):null;
  }
  var running=await Batch(false,progress.Running);
  var pending=await Batch(true,progress.Pending);
  return new(running,pending);
 }
}
