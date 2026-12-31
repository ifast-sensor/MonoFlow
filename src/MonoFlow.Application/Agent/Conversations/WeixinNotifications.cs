using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record WeixinNotification(string Source,Guid Id,string State="",Guid? DocumentId=null);

public partial interface IWorkspace
{
 Task SetWeixinNotificationsAsync(Actor actor,Guid generation,bool enabled);
 Task<string?> LockWeixinNotificationAsync(Guid generation,Guid message,Guid user);
 Task<string?> BeginWeixinNotificationAsync(Guid generation,Guid message,long startedAt);
 Task<bool> AcknowledgeWeixinNotificationAsync(Guid binding,Guid message);
 Task<InboxEntry?> WeixinScheduledNotificationAsync(Actor actor,Guid run,string state);
}

public sealed partial class AgentService
{
 public sealed record NotificationDelivery(InboxEntry Entry,string Context,IReadOnlyList<AgentProposal> Proposals);

 public Task<NotificationDelivery?> ClaimWeixinNotificationAsync(Guid generation,Guid message,CancellationToken ct)
  =>run.Write<NotificationDelivery?>(async(db,a)=>{
   ct.ThrowIfCancellationRequested();
   var payload=await db.LockWeixinNotificationAsync(generation,message,a.Id);
   if(payload is null)return null;
   var notice=System.Text.Json.JsonSerializer.Deserialize<WeixinNotification>(payload)!;
   var entry=a.IsCustomer?null:await NotificationEntryAsync(db,a,notice);
   if(entry is null){await db.FinishWeixinMessageAsync(message,"done","");return null;}
   var context=await db.BeginWeixinNotificationAsync(generation,message,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
   if(context is not null){
    var proposals=entry is {Source:"scheduled",Code:"awaiting_confirmation"}?await ScheduledNoticeProposals(db,a,entry.Id):[];
    return new(entry,context,proposals);
   }
   await db.RecordWeixinFailureAsync(message,"failed","notification/context_missing","",1,0);
   return null;
  },protectGrants:true);

 // Scheduled runs use a private conversation belonging to the recipient.
 static async Task<IReadOnlyList<AgentProposal>> ScheduledNoticeProposals(IWorkspace db,Actor actor,Guid runId)
 {
  var run=await db.ScheduledRunAsync(actor,runId);
  if(run is not {ConversationId:Guid conversation,TurnId:Guid turnId}||
     await db.AgentConversationAsync(actor,conversation) is not {Kind:"private"} chat||chat.OwnerId!=actor.Id||
     await db.AgentTurnAsync(actor,conversation,turnId) is not {State:"ready"} turn)return [];
  var proposals=await db.AgentProposalsAsync(actor,conversation,[turnId]);
  if(!await CanReadTurn(db,actor,turn,proposals))return [];
  var pending=proposals.Where(p=>p.State=="pending"&&p.ApprovalReady&&p.ExpiresAt>DateTime.UtcNow).ToArray();
  foreach(var p in pending)LoadConfirmationCard(p,await db.AgentApprovalAsync(actor,conversation,p.Id));
  return pending;
 }

 static async Task<InboxEntry?> NotificationEntryAsync(IWorkspace db,Actor a,WeixinNotification notice)
 {
  if(notice.Source=="scheduled")return await db.WeixinScheduledNotificationAsync(a,notice.Id,notice.State);
  if(notice.Source=="workitem"){
   var item=await db.WorkItemAsync(a.CompanyId,notice.Id);
   if(item is not {Status:"open"}||item.AssigneeId!=a.Id)return null;
   var document=await db.CollaborationDocumentAsync(a.CompanyId,item.Target);
   return document is not null&&CollaborationService.TaskStateAllows(item.Target.Kind,document.Status,"business")&&CollaborationService.CanReceiveTask(a,document.Access,item.Target.Kind,"business")
    ?new InboxEntry{Id=item.Id,Kind=item.Target.Kind,ResourceId=item.Target.Id,Number=document.Number,Source="workitem",Title=item.Title,DueDate=item.DueDate}:null;
  }
  if(notice.Source!="delivery"||notice.DocumentId is not Guid order)return null;
  var target=await db.CollaborationDocumentAsync(a.CompanyId,new("order",order));
  if(target is not {Status:"confirmed"}||!CollaborationService.CanReceiveTask(a,target.Access,"order","delivery"))return null;
  var delivery=(await db.DeliveryWorksAsync(a,order)).SingleOrDefault(w=>w.Id==notice.Id&&w.AssigneeId==a.Id&&w.State=="open");
  return delivery is null?null:new InboxEntry{Id=delivery.Id,Kind="order",ResourceId=order,Number=target.Number,Code="manual_delivery",Title=delivery.Title,DueDate=delivery.DueDate};
 }
}
