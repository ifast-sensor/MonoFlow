using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public enum AgentToolEffect { Read, Prepare, AuxiliaryWrite, Commit }
// MAF 的工具定义只提供无类型扩展袋，键名集中在这里，避免调用链两边各写一份字符串。
public static class AgentToolMetadata
{
 public const string Effect="monoflow.effect";
 public const string SupportsRevision="monoflow.supports_revision";
 public const string Batchable="monoflow.batchable";
}
public sealed record AgentTool(string Name,string Description,JsonElement Schema)
{
 public AgentToolEffect Effect{get;init;}=AgentToolEffect.Read;
 // 提案控制字段是工具能力，不是名字前缀：只有 Prepare 类工具接收
 // expectedHash/replaceProposalId；Batchable 只用于 prepare_operations 这种父级容器。
 public bool SupportsRevision=>Effect==AgentToolEffect.Prepare;
 public bool Batchable{get;init;}
 public string[] AudiencePermissions{get;init;}=[];
 // Any-of gate for tools registered under alternative capabilities (for example assign or complete).
 public string[] AudienceAnyPermissions{get;init;}=[];
 public string[] AudienceOwnerPermissions{get;init;}=[];
 public bool InternalAudience{get;init;}
}
public sealed record AgentCall(string Id,string Name,string Arguments);
public sealed record ModelToolError(string Code,string Tool,int CallIndex);
public sealed record ModelObservation(Guid Id,string ProviderModel,string ResponseId,long InputBytes,long DurationMs,long? PromptTokens,long? CompletionTokens)
{public ModelToolError? ToolError{get;init;}public long? CachedTokens{get;init;}public long? CacheWriteTokens{get;init;}public long? ReasoningTokens{get;init;}public long? FirstOutputMs{get;init;}public string FinishReason{get;init;}="";public int ToolCallCount{get;init;}public string ResponseFields{get;init;}="";public string Phase{get;init;}="response";public string Status{get;init;}="completed";}
// Provider continuation is turn-local and server-only. Never expose it as a page DTO.
public sealed record AgentProviderMessage(string ApiFormat,JsonElement Output);
public sealed record AgentNativeEvent(string Id,string Tool,string Status,IReadOnlyList<AgentWebReference> Sources,string Evidence="")
{public string Text{get;init;}="";}
public sealed record AgentWebPageRead(string Url,string CallStatus,string ContentStatus,IReadOnlyList<string> ExtractionIds);
public sealed record AgentWebExtraction(string Id,IReadOnlyList<string> Urls,string Content);
public sealed record AgentWebReadResult(string Content,IReadOnlyList<AgentWebPageRead> Pages,IReadOnlyList<AgentWebExtraction> Extractions,ModelObservation? Observation=null);
public sealed record AgentModelReply(string Text,AgentCall? Call=null)
{
 public ModelObservation? Observation{get;init;}
 public IReadOnlyList<AgentCall> Calls{get;init;}=[];
 public AgentProviderMessage? ProviderMessage{get;init;}
 public bool NeedsContinuation{get;init;}
 public IReadOnlyList<AgentNativeEvent> NativeEvents{get;init;}=[];
 // Requests the transport answered by itself, without handing a call the framework could not execute to it.
 public IReadOnlyList<ModelObservation> Absorbed{get;init;}=[];
};
public interface IAgentTokenCounter
{
 int Count(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools);
 // 裁剪循环可复用分段计数；发送前仍用 Count 校验完整请求。
 int CountForCompaction(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools)=>Count(connection,messages,tools);
 void Observe(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,long promptTokens){}
}
public interface IAgentModel
{
 Task<AgentWebReadResult> ReadWebAsync(ModelConnection connection,IReadOnlyList<string> urls,string purpose,Func<AgentNativeEvent,Task> nativeEvent,CancellationToken token)=>throw new RuleViolation("当前模型不支持独立网页读取。","parameters");
 Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token);
 Task<AgentModelReply> SummarizeAsync(ModelConnection connection,IReadOnlyList<object> messages,CancellationToken token)=>CompleteAsync(connection,messages,[],token);
 Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task> textDelta,Func<AgentNativeEvent,Task> nativeEvent,CancellationToken token)
  =>CompleteStreamingAsync(connection,messages,tools,textDelta,token);
 // granted is the framework's capability state for this request: once the round budget is spent the
 // tool list is empty and no vendor-native capability may remain reachable in the same request.
 Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,bool granted,Func<string,Task> textDelta,Func<AgentNativeEvent,Task> nativeEvent,CancellationToken token)
  =>CompleteWithEventsAsync(connection,messages,tools,textDelta,nativeEvent,token);
 async Task<AgentModelReply> CompleteStreamingAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task> textDelta,CancellationToken token)
 {var reply=await CompleteAsync(connection,messages,tools,token);if(reply.Text.Length>0)await textDelta(reply.Text);return reply;}
}
public partial interface IWorkspace
{
 Task<T> PreviewAgentOperationsAsync<T>(Actor a,Guid turn,Func<Task<T>> work);
 Task ClearAgentPreviewProposalAsync(Actor a,Guid turn);
 Task SaveAgentOperationsResultAsync(Actor a,Guid proposal,string json);
 Task RecordModelObservationAsync(Actor a,Guid turn,int round,Guid modelVersion,ModelObservation observation,string tool);
 // Tokens already booked to this user inside the current business day; backs the per-user model spend guard.
 // The window starts at the later of Beijing midnight and the admin's last manual reset.
 Task<ModelQuotaState> ModelQuotaAsync(Actor a,DateTime dayStartUtc);
 Task<IReadOnlyList<ModelUsageDay>> ModelUsageDaysAsync(Actor a,DateTime sinceUtc);
 Task<IReadOnlyList<ModelLatency>> ModelLatencyAsync(Actor a,DateTime sinceUtc,ModelUsageQuery q);
 Task<PageResult<ModelUsageRow>> ModelUsagePageAsync(Actor a,DateTime sinceUtc,ModelUsageQuery q);
 Task AppendAgentEventAsync(Actor a,AgentProgressEvent item);
 Task AppendAgentEventsAsync(Actor a,IReadOnlyList<AgentProgressEvent> items);
 Task<bool> AgentTurnRunningAsync(Actor a,Guid conversation,Guid turn);
 Task<bool> AgentConversationRunningAsync(Actor a,Guid conversation);
 Task<IReadOnlyList<AgentProgressEvent>> AgentEventsAsync(Actor a,Guid conversation,IReadOnlyList<Guid>? turnIds=null,AgentEventPart part=AgentEventPart.Full);
 Task<IReadOnlyList<AgentConversation>> AgentConversationsAsync(Actor a,bool archived=false,int limit=100,bool personalOnly=false,Guid? templateId=null);
 Task<AgentConversationPage> AgentConversationsPageAsync(Actor a,bool archived,AgentConversationCursor? before=null,AgentConversationCursor? through=null);
 Task<AgentConversation?> AgentConversationAsync(Actor a,Guid id);
 Task CreateAgentConversationAsync(Actor a,Guid id,string stamp,Guid? templateId=null,string title="独立对话",bool keepTitle=false,bool temporary=false);
 Task SetAgentConfirmationModeAsync(Actor a,Guid id,string mode);
 Task RecordAgentConfirmationAsync(Actor a,AgentProposal proposal,string source,Guid? confirmationMessageId=null);
 Task RenameAgentConversationAsync(Actor a,Guid id,string title);
 Task GenerateAgentConversationTitleAsync(Actor a,Guid id,Guid turn,string title);
 Task ArchiveAgentConversationAsync(Actor a,Guid id,bool archived);
 Task<AgentConversation?> PersonalAgentConversationAsync(Actor a,Guid id);
 Task DeleteAgentConversationAsync(Actor a,Guid id);
 Task DeleteAgentExchangeAsync(Actor a,Guid conversation,IReadOnlyList<Guid> turns);
 Task UpdateAgentGuardAsync(Actor a,Guid id,AgentGuard guard);
 Task<IReadOnlyList<AgentTurn>> AgentTurnsAsync(Actor a,Guid conversation);
 // 回合级读取：模型每轮都要核对同一回合，取整段会话再筛会让长对话的每轮都付一次全量代价。
 Task<AgentTurn?> AgentTurnAsync(Actor a,Guid conversation,Guid turn);
 Task<string> AgentReadRevisionAsync();
 Task<long> CompactAgentReadRevisionAsync();
 Task<AgentTurnPage> AgentTurnsPageAsync(Actor a,Guid conversation,AgentTurnWindow window);
 Task StartAgentTurnAsync(Actor a,AgentTurn turn,int seconds);
 Task<bool> RenewAgentTurnAsync(Actor a,Guid conversation,Guid turn,int seconds);
 Task FinishAgentTurnAsync(Actor a,Guid id,string state,string answer,string error);
 Task RecoverAgentTurnsAsync(Actor a,Guid conversation);
 Task<IReadOnlyList<AgentProposal>> AgentProposalsAsync(Actor a,Guid conversation,IReadOnlyList<Guid>? turnIds=null,IReadOnlyList<Guid>? sourceProposals=null);
 Task AddAgentProposalAsync(Actor a,AgentProposal proposal);
 Task ChangeAgentProposalAsync(Actor a,Guid id,string state,Guid? result=null,string number="");
 Task SupersedeAgentProposalsAsync(Actor a,Guid conversation);
 Task RebaseAgentProposalAsync(Actor a,Guid proposal,Guid turn,string expectedHash);
}
