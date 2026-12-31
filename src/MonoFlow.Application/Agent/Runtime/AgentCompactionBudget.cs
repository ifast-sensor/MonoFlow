using Microsoft.Extensions.AI;
namespace MonoFlow.Application;

// MAF 每移除一组都会检查容量；只累计已算好的消息成本，避免反复序列化整段历史。
internal sealed class AgentCompactionBudget(ModelConnection connection,IAgentTokenCounter counter,CancellationToken token,IReadOnlyList<AgentTool>? tools=null,string? instructions=null)
{
 readonly Dictionary<ChatMessage,int> costs=new(ReferenceEqualityComparer.Instance);
 readonly int empty=counter.CountForCompaction(connection,[],[]);
 readonly int fixedCost=counter.CountForCompaction(connection,AgentMessages.ToProvider(string.IsNullOrWhiteSpace(instructions)?[]:[new(ChatRole.System,instructions)]),tools??[]);
 double factor=1;
 int Cost(ChatMessage message)
 {
  token.ThrowIfCancellationRequested();
  if(!costs.TryGetValue(message,out var cost))costs[message]=cost=Math.Max(0,counter.CountForCompaction(connection,AgentMessages.ToProvider([message]),[])-empty);
  return cost;
 }
 public int Count(IEnumerable<ChatMessage> messages)
 {
  token.ThrowIfCancellationRequested();long total=fixedCost;foreach(var message in messages)total+=Cost(message);
  return (int)Math.Min(int.MaxValue,Math.Ceiling(total*factor));
 }
 public int MessageCost(ChatMessage message)=>(int)Math.Ceiling(Cost(message)*factor);
 // 分段和整包的校准可能不同，只向保守方向修正；最终请求仍走原来的完整容量检查。
 public void Calibrate(IReadOnlyList<ChatMessage> messages,int fullCount)
 {
  var estimate=Count(messages);if(estimate>0)factor=Math.Max(1,(double)fullCount/estimate);
 }
}
