using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public sealed partial class AgentRunService
{
 sealed record GroupMessage(AgentRunIdentity Identity,Guid Id,Guid Executor);
 readonly Dictionary<Guid,List<GroupMessage>> groupMessages=[];
 readonly Dictionary<Guid,Task> groupWorkers=[];
 readonly CancellationTokenSource groupStop=new();
 readonly GroupReplyNotices notices=new();
 public event Action<Guid>? GroupChanged;
 // 页面读取回执；写入只在持有提交互斥门的调用点发生。
 public GroupReplyNotice? Notice(Guid conversation){lock(gate)return notices.Get(conversation);}
 void NotifyGroup(Guid conversation)
 {
  foreach(var observer in GroupChanged?.GetInvocationList().Cast<Action<Guid>>()??[])
   try{observer(conversation);}catch(Exception ex)when(ex is not OutOfMemoryException){logger.LogDebug("Agent group observer detached: {Type}",ex.GetType().Name);}
 }
 async Task SendGroupAsync(AgentRunIdentity identity,Guid conversation,ConversationComposerSubmission submission,CancellationToken token=default)
 {
  using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,groupStop.Token);token=linked.Token;token.ThrowIfCancellationRequested();
  lock(gate)RequireAccepting();
  await using var scope=scopes.CreateAsyncScope();scope.ServiceProvider.GetRequiredService<AgentRunUser>().Bind(identity);
  var agent=scope.ServiceProvider.GetRequiredService<AgentService>();
  // 保存使用真实发送人的身份；已有运行时，保存和注入共用它的提交互斥门。
  Task<bool> Save(){token.ThrowIfCancellationRequested();return agent.SendGroupMessageAsync(conversation,submission.Key,submission.Text,submission.Files,token,submission.Mentions);}
  var message=new AgentRunMessage(submission.Key,"",[],[]){StoredGroupMessage=true};
  Run? active;lock(gate)runs.TryGetValue(conversation,out active);
  if(active is {Finished:false,AcceptsInput:true}){
   try{if(await active.Input.SaveAndAppendAsync(Save,message,token))return;}
   catch(MonoFlow.Domain.RuleViolation ex)when(ex.Code=="group_input_limit"){/* 已保存的超额消息转入后续群聊队列。 */}
  }else{
   if(!await Save())return;
   // 保存时可能恰好启动了新回复，再尝试交给该运行。
   lock(gate)runs.TryGetValue(conversation,out active);
   if(active is {Finished:false,AcceptsInput:true}){
    try{if(await active.Input.AppendAsync(message,token))return;}
    catch(MonoFlow.Domain.RuleViolation ex)when(ex.Code=="group_input_limit"){}
   }
  }
  var mentioned=submission.Mentions.Any(m=>m.Type=="assistant"&&m.Id=="xiaoyi");
  if(!(await agent.AvailabilityAsync()).Ready){bool changed;lock(gate)changed=notices.Unavailable(conversation,mentioned);if(changed)NotifyGroup(conversation);return;}
  lock(gate){
   if(stopping||token.IsCancellationRequested)return;
   if(!groupMessages.TryGetValue(conversation,out var pending))groupMessages[conversation]=pending=[];
   pending.Add(new(identity,submission.Key,submission.Executor));
   notices.Receive(conversation,mentioned);
   if(!groupWorkers.ContainsKey(conversation))groupWorkers[conversation]=Task.Run(()=>ReplyToGroup(conversation));
  }
  NotifyGroup(conversation);
 }
 async Task ReplyToGroup(Guid conversation)
 {
  try{
   while(true){
    await Task.Delay(400,groupStop.Token);
    Task? work=null;var key=Guid.Empty;var queued=false;var retryBusy=false;
    lock(gate){
     if(stopping)return;
     var pending=groupMessages[conversation];if(pending.Count==0)return;
     var first=pending[0];
     // Wait for an existing reply or confirmation, and share the normal per-user run limit.
     if(runs.TryGetValue(conversation,out var active)&&!active.Finished||runs.Values.Count(r=>!r.Finished&&r.CountsSlot&&r.Identity.UserId==first.Identity.UserId)>=MaximumConcurrentRuns){queued=notices.Queue(conversation);}
     else{
      var batch=pending.Take(100).ToArray();pending.RemoveRange(0,batch.Length);
      var ids=batch.Select(m=>m.Id).ToArray();
      key=Guid.NewGuid();var receipt=notices.Get(conversation);
      work=Start(first.Identity,conversation,key,"group/"+key,async(agent,r)=>{
       try{
        await agent.ReplyToGroupAsync(conversation,key,ids,first.Executor,r.Stop.Token,e=>{
         if(e.Kind=="started"){
          bool changed;lock(gate)changed=ReferenceEquals(notices.Get(conversation),receipt)&&notices.Start(conversation,key);
          if(changed)NotifyGroup(conversation);
         }
         return Publish(r,e);
        },liveInput:r.Input);
       }catch(RuleViolation ex)when(ex.Code=="agent_busy"&&r.Turn==Guid.Empty&&!r.Stop.IsCancellationRequested){
        // The messages are saved, but no reply turn was admitted. Put the original batch ahead of later arrivals.
        lock(gate){pending.InsertRange(0,batch);retryBusy=true;queued=notices.Queue(conversation);}
       }
      },waitFinal:true,acceptsInput:true,executor:first.Executor);
      // Start's accepted promise serves foreground requests; observe it for queued executions too.
      _=runs[conversation].Accepted.Task.ContinueWith(t=>{_ = t.Exception;},TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously);
     }
    }
    if(work is null&&queued)NotifyGroup(conversation);
    if(work is null)continue;
    await work;
    if(retryBusy){
     if(queued)NotifyGroup(conversation);
     await Task.Delay(TimeSpan.FromSeconds(3),groupStop.Token);
     continue;
    }
    bool cleared;lock(gate)cleared=notices.Clear(conversation,key);
    if(cleared)NotifyGroup(conversation);
   }
  }
  catch(OperationCanceledException)when(groupStop.IsCancellationRequested){}
  catch(Exception ex)when(ex is not OutOfMemoryException){logger.LogWarning("Group reply queue ended for {Conversation}: {Type}",conversation,ex.GetType().Name);}
  finally{
   bool cleared=false;
   lock(gate){groupWorkers.Remove(conversation);if(!stopping&&groupMessages.TryGetValue(conversation,out var pending)&&pending.Count>0)groupWorkers[conversation]=Task.Run(()=>ReplyToGroup(conversation));else{groupMessages.Remove(conversation);cleared=notices.Clear(conversation);}}
   if(cleared)NotifyGroup(conversation);
  }
 }
}
