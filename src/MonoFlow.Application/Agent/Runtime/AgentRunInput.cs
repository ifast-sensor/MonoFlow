using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record AgentRunMessage(Guid Key,string Text,IReadOnlyList<ConversationUpload> Files,IReadOnlyList<ConversationMention> Mentions)
{
 // 群聊只引用已由发送人保存的消息，不传递或冒用发送人的登录身份。
 public bool StoredGroupMessage{get;init;}
}

// Admission and writes share a gate; MAF owns the actual per-session message queue.
public sealed class AgentRunInput
{
 readonly SemaphoreSlim gate=new(1,1);
 readonly TaskCompletionSource<bool> ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
 Func<AgentRunMessage,Task>? append;bool closed;int received,observed;
 internal bool HasUnobserved=>Volatile.Read(ref received)>Volatile.Read(ref observed);
 internal void Open(Func<AgentRunMessage,Task> handler){append=handler;ready.TrySetResult(true);}
 internal void Received()=>Interlocked.Increment(ref received);
 internal void Observe(int count)=>Interlocked.Exchange(ref observed,count);
 internal async Task<T> InspectAsync<T>(Func<Task<T>> read,CancellationToken token=default){await gate.WaitAsync(token);try{token.ThrowIfCancellationRequested();return await read();}finally{gate.Release();}}
 internal async Task ResumeAsync(){await gate.WaitAsync();try{closed=false;}finally{gate.Release();}}
 public async Task<bool> AppendAsync(AgentRunMessage message,CancellationToken token=default)
 {
  if(!await ready.Task.WaitAsync(token))return false;
  await gate.WaitAsync(token);try{token.ThrowIfCancellationRequested();if(closed)return false;await append!(message);return true;}finally{gate.Release();}
 }
 // 群消息按发送人身份落库，再交给当前运行；整个接入与业务提交互斥，避免保存与注入之间漏过一次提交。
 public async Task<bool> SaveAndAppendAsync(Func<Task<bool>> save,AgentRunMessage message,CancellationToken token=default)
 {
  var accepting=await ready.Task.WaitAsync(token);
  await gate.WaitAsync(token);try{token.ThrowIfCancellationRequested();if(!await save())return true;if(!accepting||closed)return false;await append!(message);return true;}finally{gate.Release();}
 }
 internal async Task<bool> TryCloseAsync()
 {
  await gate.WaitAsync();try{if(HasUnobserved)return false;closed=true;return true;}finally{gate.Release();}
 }
 internal async Task<T> WriteAsync<T>(Func<Task<T>> write)
 {
  await gate.WaitAsync();try{if(HasUnobserved)throw new RuleViolation("收到新的补充指令，请先处理后再提交。","new_input_pending");return await write();}finally{gate.Release();}
 }
 public async Task CloseAsync(){await gate.WaitAsync();try{closed=true;append=null;ready.TrySetResult(false);}finally{gate.Release();}}
}
