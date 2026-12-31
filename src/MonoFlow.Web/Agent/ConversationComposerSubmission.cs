using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;
public sealed record ConversationComposerSubmission(Guid Key,string Text,bool InvokeAgent,Guid Executor,IReadOnlyList<ConversationUpload> Files)
{public IReadOnlyList<MonoFlow.Domain.ConversationMention> Mentions{get;init;}=[];}

// 当前浏览器连接内保留发件队列和待上传附件，切换页面不丢失失败消息；服务端接收不等于模型已处理。
public sealed class ConversationOutbox:IDisposable
{
 public sealed class Message(Guid conversation,Guid author,string name,bool group,ConversationComposerSubmission submission,IReadOnlyList<StagedUploadFile> files)
 {
  public Guid Conversation{get;}=conversation;public Guid Author{get;}=author;public string AuthorName{get;}=name;public bool Group{get;}=group;
  public ConversationComposerSubmission Submission{get;}=submission;public DateTime CreatedAt{get;}=DateTime.UtcNow;
  public bool Sending{get;internal set;}=true;public bool Accepted{get;internal set;}public string? Error{get;internal set;}
  public bool Queued{get;internal set;}
  public int Attempts{get;internal set;}
  internal bool Paused;
  internal Func<Message,CancellationToken,Task>? Deliver;
  internal void Release(){foreach(var file in files)FileUploadStaging.Delete(file);}
 }
 readonly object gate=new();readonly List<Message> messages=[];bool disposed;
 sealed class Lane { public CancellationTokenSource Stop=new();public Task Work=Task.CompletedTask; }
 readonly Dictionary<(Guid Conversation,Guid Author),Lane> lanes=[];
 public event Action? Changed;
 public IReadOnlyList<Message> For(Guid conversation,Guid author){lock(gate)return messages.Where(m=>m.Conversation==conversation&&m.Author==author).ToArray();}
 public Message Add(Guid conversation,Guid author,string name,bool group,ConversationComposerSubmission submission,IReadOnlyList<StagedUploadFile> files)
 {
  Message item;lock(gate){ObjectDisposedException.ThrowIf(disposed,this);item=new(conversation,author,name,group,submission,files);messages.Add(item);}Changed?.Invoke();return item;
 }
 public bool CanRetry(Message item){lock(gate)return !disposed&&!item.Sending&&!item.Accepted&&(!lanes.TryGetValue((item.Conversation,item.Author),out var lane)||!lane.Stop.IsCancellationRequested)&&messages.FirstOrDefault(m=>m.Conversation==item.Conversation&&m.Author==item.Author&&!m.Accepted)==item;}
 public void Schedule(Message item,Func<Message,CancellationToken,Task> deliver)
 {
  lock(gate){ObjectDisposedException.ThrowIf(disposed,this);item.Deliver=deliver;item.Queued=true;StartLane(item.Conversation,item.Author);}Changed?.Invoke();
 }
 public bool Retry(Message item)
 {
  lock(gate){if(!CanRetry(item))return false;foreach(var pending in messages.Where(m=>m.Conversation==item.Conversation&&m.Author==item.Author&&(m==item||m.Paused))){pending.Paused=false;pending.Sending=true;pending.Error=null;pending.Queued=true;}StartLane(item.Conversation,item.Author);}Changed?.Invoke();return true;
 }
 void StartLane(Guid conversation,Guid author)
 {
  var key=(conversation,author);if(lanes.ContainsKey(key))return;
  var lane=new Lane();lanes.Add(key,lane);lane.Work=Drain(key,lane);
 }
 async Task Drain((Guid Conversation,Guid Author) key,Lane lane)
 {
  // Admission returns immediately; neither transport nor refresh holds the composer callback.
  await Task.Yield();
  try{while(true){
   Message? item;
   lock(gate){
    if(disposed||lane.Stop.IsCancellationRequested)return;
    item=messages.FirstOrDefault(m=>m.Conversation==key.Conversation&&m.Author==key.Author&&!m.Accepted);
    if(item is null||!item.Sending||item.Deliver is null)return;
    item.Queued=false;item.Attempts++;
   }
   Changed?.Invoke();
   try{await item.Deliver(item,lane.Stop.Token);}
   catch(Exception ex)when(ex is not OutOfMemoryException){Fail(item,ex is OperationCanceledException?"发送已暂停，可重试。":"消息提交失败，请重试。");}
   finally{Finish(item);}
   // Unknown delivery must be resolved before a later correction can overtake it.
   if(!item.Accepted)return;
  }}finally{
   lock(gate){lanes.Remove(key);var next=messages.FirstOrDefault(m=>m.Conversation==key.Conversation&&m.Author==key.Author&&!m.Accepted);if(!disposed&&!lane.Stop.IsCancellationRequested&&next is {Sending:true,Deliver:not null})StartLane(key.Conversation,key.Author);}
   lane.Stop.Dispose();
   Changed?.Invoke();
  }
 }
 public Task PauseAsync(Guid conversation,Guid author)
 {
  Task work;lock(gate){
   lanes.TryGetValue((conversation,author),out var lane);lane?.Stop.Cancel();work=lane?.Work??Task.CompletedTask;
   foreach(var item in messages.Where(m=>m.Conversation==conversation&&m.Author==author&&!m.Accepted&&m.Queued)){item.Paused=true;item.Sending=false;item.Queued=false;item.Error="发送已暂停，可重试。";}
  }Changed?.Invoke();return work;
 }
 // 普通会话和模板协助共用投递、幂等核验及失败重试，不让页面生命周期拥有模型运行。
 public async Task DeliverAsync(Message pending,AgentService agent,AgentRunService runs,Func<Task<AgentRunIdentity>> identity,CancellationToken token)
 {
  try
  {
   token.ThrowIfCancellationRequested();
   if(pending.Attempts==1||!await agent.MessageSavedAsync(pending.Conversation,pending.Submission.Key))
    await runs.SendAsync(await identity(),pending.Conversation,pending.Submission,pending.Group,token);
   Accept(pending);
  }
  catch(Exception ex)when(ex is not OutOfMemoryException)
  {
   try{if(await agent.MessageSavedAsync(pending.Conversation,pending.Submission.Key))Accept(pending);}
   catch(Exception check)when(check is not OutOfMemoryException){}
   Fail(pending,ex is RuleViolation?ex.Message:ex is OperationCanceledException?"发送已暂停，可重试。":"消息提交失败，请重试。");
  }
 }
 public Task WhenIdleAsync(Guid conversation,Guid author){lock(gate)return lanes.TryGetValue((conversation,author),out var lane)?lane.Work:Task.CompletedTask;}
 public void Accept(Message item){lock(gate){item.Accepted=true;item.Error=null;}Changed?.Invoke();}
 public void Fail(Message item,string error){lock(gate){if(!item.Accepted)item.Error=error;}Changed?.Invoke();}
 public void Finish(Message item){lock(gate){item.Sending=false;if(disposed||item.Accepted||!messages.Contains(item)){item.Deliver=null;item.Release();}}Changed?.Invoke();}
 public void Reconcile(Guid conversation,Guid author,IEnumerable<Guid> saved)
 {
  var ids=saved.ToHashSet();bool changed=false;
  lock(gate){foreach(var item in messages.Where(m=>m.Conversation==conversation&&m.Author==author&&ids.Contains(m.Submission.Key)).ToArray()){
   item.Accepted=true;item.Error=null;messages.Remove(item);if(!item.Sending||item.Queued){item.Deliver=null;item.Release();}changed=true;
  }if(changed&&!disposed&&messages.Any(m=>m.Conversation==conversation&&m.Author==author&&!m.Accepted))StartLane(conversation,author);}
  if(changed)Changed?.Invoke();
 }
 public void Dispose(){lock(gate){disposed=true;foreach(var lane in lanes.Values.ToArray())lane.Stop.Cancel();foreach(var item in messages.Where(m=>!m.Sending||m.Queued))item.Release();messages.Clear();Changed=null;}}
}
