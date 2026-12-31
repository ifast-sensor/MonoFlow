#pragma warning disable MAAI001 // 使用已锁定版本的 MAF 会话存储扩展。

using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record AgentFrameworkState(string Json,string Scope);
public sealed record AgentMessageRecord(Guid TurnId,string Json);
public partial interface IWorkspace
{
 Task<AgentFrameworkState?> AgentFrameworkStateAsync(Actor actor,Guid conversation);
 Task SaveAgentFrameworkStateAsync(Actor actor,Guid conversation,string json,string scope);
 Task<IReadOnlyList<AgentMessageRecord>> AgentMessagesAsync(Actor actor,Guid conversation,IReadOnlyList<Guid> turns);
 Task SaveAgentMessagesAsync(Actor actor,Guid turn,string json);
 Task<string?> AgentApprovalAsync(Actor actor,Guid conversation,Guid proposal);
 Task SaveAgentApprovalAsync(Actor actor,Guid proposal,string hash,string json);
 Task<bool> BindGroupInputAsync(Actor actor,Guid conversation,Guid turn,Guid message);
 Task ReceiveAgentInputsAsync(Actor actor,Guid turn,IReadOnlyList<Guid> messages);
}

// 绑定已授权会话；模型、成员或权限范围变化后，不再复用旧框架状态。
public sealed class WorkspaceAgentSessionStore(Func<Task<AgentFrameworkState?>> read,Func<string,Task> write,string scope):AgentSessionStore
{
 public override async ValueTask<AgentSession?> GetSessionAsync(AIAgent agent,AgentSessionStoreKey key,CancellationToken cancellationToken=default)
 {cancellationToken.ThrowIfCancellationRequested();var value=await read();return value is {Json.Length:>0}&&value.Scope==scope?await agent.DeserializeSessionAsync(JsonSerializer.Deserialize<JsonElement>(value.Json),cancellationToken:cancellationToken):null;}
 public override async ValueTask SaveSessionAsync(AIAgent agent,AgentSessionStoreKey key,AgentSession session,CancellationToken cancellationToken=default)
 {var json=await agent.SerializeSessionAsync(session,cancellationToken:cancellationToken);await write(json.GetRawText());}
 public override async ValueTask DeleteSessionAsync(AIAgent agent,AgentSessionStoreKey key,CancellationToken cancellationToken=default)
 {cancellationToken.ThrowIfCancellationRequested();await write("");}
}

// 每轮重新提供授权历史，只保存本轮新增消息，避免重复写入或恢复不可见内容。
public class WorkspaceChatHistoryProvider(IReadOnlyList<ChatMessage> history,Func<IReadOnlyList<ChatMessage>,Task> save):ChatHistoryProvider
{
 readonly List<ChatMessage> current=[];
 readonly HashSet<string> seen=new(StringComparer.Ordinal);
 bool dirty;
 protected override ValueTask<IEnumerable<ChatMessage>> ProvideChatHistoryAsync(InvokingContext context,CancellationToken cancellationToken=default)
  =>ValueTask.FromResult<IEnumerable<ChatMessage>>(history.Concat(current));
 protected override async ValueTask StoreChatHistoryAsync(InvokedContext context,CancellationToken cancellationToken=default)
 {
  Add(Keep(context.RequestMessages,context.ResponseMessages,context.InvokeException));
  await SaveAsync();
 }
 // 请求发出前先保存完整调用与回执，防止框架异常回调缺少中途已完成的结果。
 public async Task CaptureRequestAsync(IReadOnlyList<ChatMessage> messages,Guid turn)
 {
  var start=messages.ToList().FindIndex(m=>m.MessageId?.StartsWith(turn+"/",StringComparison.Ordinal)==true);
  if(start<0)return;
  Add(messages.Skip(start));await SaveAsync();
 }
 // 没有新增消息时重写同一个回合的整段 JSON 没有意义。
 async Task SaveAsync(){if(!dirty)return;await save(current);dirty=false;}
 void Add(IEnumerable<ChatMessage> messages)
 {
  foreach(var message in messages){
   if(message.Role==ChatRole.System||message.Role.Value=="developer")continue;
   if(history.Any(m=>m.MessageId is not null&&m.MessageId==message.MessageId))continue;
   message.MessageId??=Guid.NewGuid().ToString("N");
   if(seen.Add(message.MessageId)){current.Add(message);dirty=true;}
  }
 }
 // 失败时保留请求中的已完成结果，只丢弃可能含有无回执调用的未完成响应。
 public static IReadOnlyList<ChatMessage> Keep(IEnumerable<ChatMessage> request,IEnumerable<ChatMessage>? response,Exception? error)
  =>error is null?request.Concat(response??[]).ToArray():request.ToArray();
}
// 当前规则通过 Instructions 进入每轮请求，不混入持久化对话。
public sealed class WorkspaceAgentContextProvider(IReadOnlyList<ChatMessage> messages):AIContextProvider
{
 protected override ValueTask<AIContext> ProvideAIContextAsync(InvokingContext context,CancellationToken cancellationToken=default)
  =>ValueTask.FromResult(new AIContext{Instructions=string.Join("\n\n",messages.Select(m=>m.Text))});
}
