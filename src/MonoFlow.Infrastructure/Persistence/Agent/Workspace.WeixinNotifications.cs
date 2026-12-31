using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;

namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
 const string ScheduledInboxResult="(r.state IN ('awaiting_confirmation','failed','missed') OR (r.state='succeeded' AND r.notification_policy='all'))";

 public async Task SetWeixinNotificationsAsync(Actor a,Guid generation,bool enabled)
 {
  if(a.IsCustomer)throw new RuleViolation("当前账号不能接收微信通知。");
  var binding=await One<Guid?>("UPDATE weixin_bindings SET notifications_enabled=@enabled WHERE user_id=@Id AND generation=@generation AND state='active' RETURNING id",new{a.Id,generation,enabled});
  if(binding is null)throw new RuleViolation("微信连接已变化，请刷新后再试。");
  if(!enabled)await CancelWeixinNotificationsAsync(a.Id);
  await Audit(a,"weixin.notifications",binding.Value,enabled?"开启微信通知":"关闭微信通知");
 }

 public Task<string?> LockWeixinNotificationAsync(Guid generation,Guid message,Guid user)=>One<string>("""
  SELECT m.payload FROM weixin_bindings b JOIN weixin_messages m ON m.binding_id=b.id
  WHERE b.generation=@generation AND b.user_id=@user AND b.state='active' AND b.notifications_enabled
   AND m.id=@message AND m.phase='notification' AND m.retry_after<=now() FOR UPDATE OF b,m
  """,new{generation,message,user});

 public Task<string?> BeginWeixinNotificationAsync(Guid generation,Guid message,long startedAt)=>One<string>("""
  WITH recipient AS (
   UPDATE weixin_bindings SET last_notification_at=greatest(last_notification_at,@startedAt)
   WHERE generation=@generation AND reply_context<>'' RETURNING id,reply_context
  )
  UPDATE weixin_messages m SET phase='notification_sending',retry_after=now()+interval '10 minutes' FROM recipient
  WHERE m.id=@message AND m.binding_id=recipient.id RETURNING recipient.reply_context
  """,new{generation,message,startedAt});

 // An interrupted send has an unknown outcome. Keep the inbox item and never replay it on a new connection.
 const string UnconfirmedNotification="phase='failed',failure='notification/unconfirmed',payload='',completed_at=now()";

 Task ClosePreviousNotificationAttemptsAsync(Guid binding)=>Execute($$"""
  WITH interrupted AS (
   UPDATE weixin_messages SET {{UnconfirmedNotification}}
   WHERE binding_id=@binding AND (phase='notification_sending' OR (phase='notification' AND failures>0)) RETURNING id
  )
  UPDATE weixin_messages SET web_confirmation_only=EXISTS(SELECT FROM interrupted) OR EXISTS(
   SELECT FROM weixin_messages WHERE binding_id=@binding AND phase='failed'
    AND failure IN ('notification/unconfirmed','notification/network','notification/timeout'))
  WHERE binding_id=@binding AND phase='receipt'
  """,new{binding});

 // The provider accepted this particular queue item, even if the connection changed during HTTP.
 public async Task<bool> AcknowledgeWeixinNotificationAsync(Guid binding,Guid message)=>await Execute("""
  UPDATE weixin_messages SET phase='done',payload='',completed_at=now(),failure='',failures=0
  WHERE id=@message AND binding_id=@binding AND
   (phase='notification_sending' OR (phase='failed' AND failure='notification/unconfirmed'))
  """,new{binding,message})==1;

 Task QueueWeixinNotificationAsync(Guid user,WeixinNotification notice,string revision="")=>Execute("""
  INSERT INTO weixin_messages(id,binding_id,external_id,payload,phase)
  SELECT gen_random_uuid(),b.id,@key,@payload,'notification' FROM weixin_bindings b
  WHERE b.user_id=@user AND b.state='active' AND b.notifications_enabled FOR SHARE OF b
  ON CONFLICT(binding_id,external_id) DO NOTHING
  """,new{user,key=$"notification/{notice.Source}/{notice.Id:N}/{revision}",payload=JsonSerializer.Serialize(notice)});

 Task CancelWeixinNotificationsAsync(Guid user,string? prefix=null)=>Execute("""
  UPDATE weixin_messages m SET
   phase=CASE WHEN m.phase='notification_sending' OR m.failures>0 THEN 'failed' ELSE 'done' END,
   failure=CASE WHEN m.phase='notification_sending' OR m.failures>0 THEN 'notification/unconfirmed' ELSE '' END,
   payload='',completed_at=now()
  FROM weixin_bindings b WHERE m.binding_id=b.id AND b.user_id=@user AND m.phase IN ('notification','notification_sending')
   AND (@prefix::text IS NULL OR starts_with(m.external_id,@prefix))
  """,new{user,prefix});

 const string ScheduledWeixinResult="""
  FROM agent_scheduled_runs r JOIN agent_scheduled_tasks t ON t.company_id=r.company_id AND t.id=r.task_id
  WHERE r.id=@run AND r.owner_id=@user AND r.state=@state AND r.dismissed_at IS NULL
   AND (r.state<>'succeeded' OR (t.notify_weixin_success AND t.notification_policy='all' AND t.deleted_at IS NULL)) AND
  """;

 public Task<InboxEntry?> WeixinScheduledNotificationAsync(Actor a,Guid run,string state)=>One<InboxEntry>(
  "SELECT r.id,'automation' kind,r.id resource_id,r.name title,r.state code,'scheduled' source "+ScheduledWeixinResult+" "+ScheduledInboxResult+" AND r.company_id=@CompanyId",
  new{run,user=a.Id,state,a.CompanyId});

 async Task QueueScheduledWeixinNotificationAsync(Guid run,Guid user,string state)
 {
  var allowed=await One<bool>("SELECT EXISTS(SELECT 1 "+ScheduledWeixinResult+" "+ScheduledInboxResult+")",new{run,user,state});
  if(allowed)await QueueWeixinNotificationAsync(user,new("scheduled",run,state),state);
 }
}
