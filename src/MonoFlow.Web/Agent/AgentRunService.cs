using System.Text;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public sealed record AgentRunStatus(Guid UserId,Guid TurnId,bool Running,string Text,string Error);

// 会话执行、取消与临时文件独立于浏览器页面；群成员查看同一轮时复用已有运行。
public sealed partial class AgentRunService(IServiceScopeFactory scopes,ILogger<AgentRunService> logger,ApplicationMaintenance? maintenance=null,WeixinTyping? typing=null):IHostedService
{
 public const int MaximumConcurrentRuns=2;
 sealed class Run(AgentRunIdentity identity,Guid conversation,Guid key,string signature)
 {
  public AgentRunIdentity Identity=identity;public Guid Conversation=conversation,Key=key,Turn;
  public string Signature=signature,Error="";public StringBuilder Text=new();public bool Finished,CountsSlot=true;public DateTime FinishedAt;
  public CancellationTokenSource Stop=new();public Task? Work;
  public TaskCompletionSource Accepted=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public AgentRunInput Input=new();public Guid Executor;public bool AcceptsInput;
 }
 readonly object gate=new();readonly Dictionary<Guid,Run> runs=[];bool stopping;
 public event Action<Guid,AgentProgressEvent>? Progress;
 public AgentRunStatus? Status(Guid conversation){lock(gate)return runs.TryGetValue(conversation,out var r)?new(r.Identity.UserId,r.Turn,!r.Finished,r.Text.ToString(),r.Error):null;}
 public bool HasRunningSession(Guid session){lock(gate)return runs.Values.Any(r=>!r.Finished&&r.Identity.ScheduledRunId is null&&r.Identity.SessionId==session);}
 public bool IsRunning(Guid conversation){lock(gate)return runs.TryGetValue(conversation,out var r)&&!r.Finished;}
 public bool CanStop(Guid conversation,Guid viewer){lock(gate)return runs.TryGetValue(conversation,out var r)&&!r.Finished&&r.Identity.UserId==viewer;}
 public bool CanAppend(Guid conversation,Guid viewer,bool group=false){lock(gate)return runs.TryGetValue(conversation,out var r)&&!r.Finished&&r.AcceptsInput&&(group||r.Identity.UserId==viewer);}
 public Guid Executor(Guid conversation){lock(gate)return runs.TryGetValue(conversation,out var r)?r.Executor:Guid.Empty;}
 public async Task DisconnectWeixinAsync(AgentService agent,WeixinBinding binding){
  await agent.DisconnectWeixinAsync(binding.Generation);
  await StopWeixinAsync(binding);
 }
 internal async Task StopWeixinAsync(WeixinBinding binding){
  typing?.Stop(binding.Generation);
  Task? pending=null;
  lock(gate){
   if(runs.TryGetValue(binding.ConversationId,out var run)&&!run.Finished&&run.Identity.WeixinGeneration==binding.Generation){
    run.Stop.Cancel();pending=run.Work;
   }
  }
  if(pending is not null)await pending;
 }
 public async Task StopAsync(AgentRunIdentity identity,Guid conversation)
 {
  Run? target;lock(gate)runs.TryGetValue(conversation,out target);
  await using var scope=scopes.CreateAsyncScope();scope.ServiceProvider.GetRequiredService<AgentRunUser>().Bind(identity);
  await scope.ServiceProvider.GetRequiredService<AgentService>().GetAsync(conversation,recoverExpired:!IsRunning(conversation));
  lock(gate){
   if(target is null||target.Finished)return;
   if(target.Identity.UserId!=identity.UserId)throw new RuleViolation("只有本轮发起人可以停止处理。");
   target.Stop.Cancel();
  }
  await target.Work!;
 }
 static RuleViolation MaintenanceBusy()=>new("服务正在停止，请稍后重试。","maintenance_busy");
 void RequireAccepting(){if(stopping||maintenance?.Active==true)throw MaintenanceBusy();}
 public async Task SendAsync(AgentRunIdentity identity,Guid conversation,ConversationComposerSubmission submission,bool group,CancellationToken token=default)
 {
  token.ThrowIfCancellationRequested();
  if(group){await SendGroupAsync(identity,conversation,submission,token);return;}
  Run? active;lock(gate){RequireAccepting();runs.TryGetValue(conversation,out active);}
  if(CanAppendTo(active,identity,submission.Key)){
   if(await AppendToAsync(active!,identity,submission,token))return;
   // Admission closed during finalization: wait for its durable finish, then submit normally.
   if(active!.Work is not null)await active.Work.WaitAsync(token);
  }
  var signature=JsonSerializer.Serialize(new{submission.Text,submission.InvokeAgent,submission.Executor,group,Files=submission.Files.Select(f=>new{f.Id,f.Name,f.Size,f.Sha256})});
  var opened=new List<Stream>();
  try{await Start(identity,conversation,submission.Key,signature,async(agent,r)=>{
   var owned=new List<StagedUploadFile>();
   try
   {
    for(var i=0;i<submission.Files.Count;i++)
    {
     var file=submission.Files[i];var copy=await FileUploadStaging.StageAsync(file.Name,file.Size,opened[i],token:r.Stop.Token);owned.Add(copy);
     if(copy.Sha256!=file.Sha256)throw new RuleViolation("文件内容已变化，请重新选择。");
    }
    foreach(var stream in opened)stream.Dispose();opened.Clear();
    var uploads=submission.Files.Select((f,i)=>f with{OpenRead=()=>new FileStream(owned[i].Path,FileMode.Open,FileAccess.Read,FileShare.Read)}).ToArray();
    await agent.SendAsync(conversation,submission.Key,submission.Text,r.Stop.Token,null,e=>Publish(r,e),uploads:uploads,liveInput:r.Input);
   }
   finally{foreach(var stream in opened)stream.Dispose();foreach(var file in owned)FileUploadStaging.Delete(file);}
  },beforeLaunch:()=>{token.ThrowIfCancellationRequested();foreach(var file in submission.Files)opened.Add(file.OpenRead());},acceptsInput:true,executor:submission.Executor);}
  catch{foreach(var stream in opened)stream.Dispose();throw;}
 }
 // The transport can append to a specific attachment turn without starting a replacement run.
 internal async Task<bool> TryAppendAsync(AgentRunIdentity identity,Guid conversation,Guid turn,ConversationComposerSubmission submission,CancellationToken token)
 {
  Run? active;
  lock(gate){RequireAccepting();runs.TryGetValue(conversation,out active);}
  return active?.Key==turn&&CanAppendTo(active,identity,submission.Key)&&await AppendToAsync(active,identity,submission,token);
 }
 static bool CanAppendTo(Run? active,AgentRunIdentity identity,Guid message)
  =>active is {Finished:false,AcceptsInput:true}&&active.Key!=message&&SameLogin(active.Identity,identity);
 async Task<bool> AppendToAsync(Run active,AgentRunIdentity identity,ConversationComposerSubmission submission,CancellationToken token)
 {
  await using var scope=scopes.CreateAsyncScope();
  var user=scope.ServiceProvider.GetRequiredService<AgentRunUser>();user.Bind(identity);
  await user.GetIdAsync();
  return await active.Input.AppendAsync(new(submission.Key,submission.Text,submission.Files,submission.Mentions),token);
 }
 // 登录续期只改变有效期，不应把补充消息误判成另一轮请求；接入前仍校验当前凭据。
 static bool SameLogin(AgentRunIdentity left,AgentRunIdentity right)
  =>left.ScheduledRunId is null&&right.ScheduledRunId is null&&left.UserId==right.UserId&&left.SessionVersion==right.SessionVersion&&left.SessionId==right.SessionId;
 public Task ConfirmAsync(AgentRunIdentity identity,AgentProposal proposal)
  =>Start(identity,proposal.ConversationId,proposal.Id,"confirm/"+proposal.Hash,async(agent,r)=>{
   await agent.RespondToProposalAsync(proposal.ConversationId,proposal.Id,proposal.Hash,true,r.Stop.Token,e=>Publish(r,e),liveInput:r.Input);
   r.Accepted.TrySetResult();
  },acceptsInput:true,executor:identity.UserId);
 public Task RecheckProposalAsync(AgentRunIdentity identity,AgentProposal proposal)
  =>Start(identity,proposal.ConversationId,Guid.NewGuid(),"recheck/"+proposal.Id+"/"+proposal.Hash,async(agent,r)=>{
   await agent.RecheckProposalAsync(proposal.ConversationId,proposal.Id,proposal.Hash,r.Stop.Token,e=>Publish(r,e),liveInput:r.Input);r.Accepted.TrySetResult();
  },acceptsInput:true,executor:proposal.ExecutorUserId??identity.UserId);
 public Task RecheckOperationsAsync(AgentRunIdentity identity,AgentProposal proposal)
  =>Start(identity,proposal.ConversationId,Guid.NewGuid(),"recheck-operations/"+proposal.Id+"/"+proposal.Hash,async(agent,r)=>{
   await agent.RecheckOperationsAsync(proposal.ConversationId,proposal.Id,proposal.Hash,r.Stop.Token,e=>Publish(r,e),liveInput:r.Input);r.Accepted.TrySetResult();
  },acceptsInput:true,executor:proposal.ExecutorUserId??identity.UserId);
 public Task CancelProposalAsync(AgentRunIdentity identity,AgentProposal proposal)
  =>Start(identity,proposal.ConversationId,proposal.Id,"reject/"+proposal.Hash,async(agent,r)=>{
   await agent.CancelProposalAsync(proposal.ConversationId,proposal.Id,r.Stop.Token,e=>Publish(r,e),liveInput:r.Input);r.Accepted.TrySetResult();
  },acceptsInput:true,executor:identity.UserId);
 internal Task RunScheduledAsync(AgentScheduledRun scheduled,Guid lease,CancellationToken token)
  =>Start(new(scheduled.OwnerId,0){ScheduledRunId=scheduled.Id,Lease=lease},scheduled.ConversationId!.Value,scheduled.TurnId!.Value,"scheduled/"+scheduled.Id,
   async(agent,r)=>{using var linked=token.Register(()=>r.Stop.Cancel());await agent.SendAsync(r.Conversation,r.Key,scheduled.Prompt+(scheduled.ContextSnapshot.Length==0?"":"\n\n已核对的任务上下文：\n"+scheduled.ContextSnapshot),r.Stop.Token,progress:e=>Publish(r,e));},waitFinal:true);
 Task Start(AgentRunIdentity identity,Guid conversation,Guid key,string signature,Func<AgentService,Run,Task> work,bool countsSlot=true,Action? beforeLaunch=null,bool waitFinal=false,bool acceptsInput=false,Guid executor=default)
 {
  Run r;
  lock(gate)
  {
   RequireAccepting();
   foreach(var old in runs.Where(p=>p.Value.Finished&&p.Value.FinishedAt<DateTime.UtcNow.AddHours(-1)).Select(p=>p.Key).ToArray())runs.Remove(old);
   if(runs.TryGetValue(conversation,out var existing)&&!existing.Finished)
   {
    if(existing.Identity.UserId==identity.UserId&&existing.Key==key&&existing.Signature==signature)return existing.Accepted.Task;
    throw new RuleViolation("小易正在处理上一条消息，请完成或停止后再发送。","agent_busy");
   }
   if(countsSlot&&runs.Values.Count(x=>!x.Finished&&x.CountsSlot&&x.Identity.UserId==identity.UserId)>=MaximumConcurrentRuns)throw new RuleViolation("已有两个会话正在处理，请等待一个完成或停止后再发送。","agent_busy");
   r=new(identity,conversation,key,signature){CountsSlot=countsSlot,AcceptsInput=acceptsInput,Executor=executor};runs[conversation]=r;
   try
   {
    // Capture staged-file handles synchronously, then leave the caller's synchronization context.
    beforeLaunch?.Invoke();r.Work=Task.Run(()=>Execute(r,work));
   }
   catch{runs.Remove(conversation);r.Stop.Dispose();throw;}
  }
  return waitFinal?r.Work!:r.Accepted.Task;
 }
 async Task Execute(Run r,Func<AgentService,Run,Task> work)
 {
  try
  {
   await using var scope=scopes.CreateAsyncScope();scope.ServiceProvider.GetRequiredService<AgentRunUser>().Bind(r.Identity);
   await work(scope.ServiceProvider.GetRequiredService<AgentService>(),r);r.Accepted.TrySetResult();
  }
  catch(Exception ex)when(ex is not OutOfMemoryException)
  {
   RuleViolation rejection;
   lock(gate){
    rejection=ex as RuleViolation??(ex is OperationCanceledException&&(stopping||maintenance?.Active==true)
     ?MaintenanceBusy():new RuleViolation(ex is OperationCanceledException?"这轮已取消，之前的记录还在。":"这轮没完成，可以重试。"));
    // Admission conflicts are returned to the sender. They expire with the attempt.
    if(rejection.Code!="agent_busy"||r.Turn!=Guid.Empty)r.Error=rejection.Message;
   }
   if(r.Identity.ScheduledRunId.HasValue)r.Accepted.TrySetResult();else r.Accepted.TrySetException(rejection);logger.LogWarning("Background Agent run did not complete for conversation {Conversation}; turn {Turn}; type {Type}",r.Conversation,r.Turn,ex.GetType().Name);
  }
  finally{await r.Input.CloseAsync();lock(gate){r.Finished=true;r.FinishedAt=DateTime.UtcNow;r.Text.Clear();r.Stop.Dispose();}}
 }
 Task Publish(Run r,AgentProgressEvent item)
 {
  lock(gate)
  {
   r.Turn=item.TurnId;
   if(item.Kind=="text_delta")r.Text.Append(item.Text);
   else if(item.Kind is "model" or "commentary" or "completed" or "failed")r.Text.Clear();
  }
  if(item.Kind=="started")r.Accepted.TrySetResult();
  foreach(var observer in Progress?.GetInvocationList().Cast<Action<Guid,AgentProgressEvent>>()??[])
   try{observer(r.Conversation,item);}catch(Exception ex)when(ex is not OutOfMemoryException){logger.LogDebug("Agent observer detached: {Type}",ex.GetType().Name);}
  return Task.CompletedTask;
 }
 public Task StartAsync(CancellationToken token)=>Task.CompletedTask;
 public async Task StopAsync(CancellationToken token)
 {
  try{await QuiesceAsync(token);}catch(OperationCanceledException)when(token.IsCancellationRequested){}
 }
 public async Task QuiesceAsync(CancellationToken token)
 {
  Task[] pending;lock(gate){stopping=true;groupStop.Cancel();foreach(var r in runs.Values.Where(x=>!x.Finished))r.Stop.Cancel();pending=runs.Values.Select(x=>x.Work??Task.CompletedTask).Concat(groupWorkers.Values).ToArray();}
  await Task.WhenAll(pending).WaitAsync(token);
 }
}
