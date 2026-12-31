using System.Text.Json;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static bool IsTimeout(Exception exception)
 {
  for(Exception? current=exception;current is not null;current=current.InnerException)
   if(current is TimeoutException or MonoFlow.Domain.RuleViolation {Code:"request_timeout"})return true;
  return false;
 }
 static string ToolTimeoutResult(int seconds,(string Text,bool Prepared)? observed)
 {
  // Only a completed, structured result can describe an observed output. A
  // cancelled request can leave document caches, template drafts or a saved output;
  // neither implies that the requested business change was confirmed.
  JsonElement? observedResult=null;
  if(observed is {Prepared:false} result)
  {using var json=JsonDocument.Parse(result.Text);observedResult=json.RootElement.Clone();}
  return JsonSerializer.Serialize(new{status="timeout",code="tool_timeout",timeoutSeconds=seconds,businessSaved=false,activeProposal=false,observedResult,guidance="此调用未在时限内完整结束。只采用已返回的结果，不猜测执行状态；持久化状态以实际回执或后续查询为准。自主决定重试、换方法、澄清或说明未完成。"},ContextJson);
 }
}
