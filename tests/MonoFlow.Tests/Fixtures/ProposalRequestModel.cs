using System.Text.Json;
using MonoFlow.Application;
namespace MonoFlow.Tests;

// Business test scripts use this explicit native approval requester after preparing a proposal.
// Framework behavior is tested separately with unwrapped clients.
internal sealed class ProposalRequestModel(IAgentModel inner,string title="",IReadOnlyList<string>? suggestions=null,bool requireConfirmation=false,string confirmationReason="",bool continueAfterCommit=false):IAgentModel
{
 AgentModelReply? pendingReply;
 readonly HashSet<string> searched=new(StringComparer.Ordinal);
 AgentModelReply? TakePending(){var value=pendingReply;pendingReply=null;if(value is null)searched.Clear();return value;}
 static bool Committed(IReadOnlyList<object> messages){var last=messages.Select(m=>JsonSerializer.SerializeToElement(m)).LastOrDefault();if(last.ValueKind==JsonValueKind.Undefined||last.GetProperty("role").GetString()!="tool")return false;if(last.GetProperty("content").GetString()?.StartsWith("{")!=true)return false;using var json=JsonDocument.Parse(last.GetProperty("content").GetString()!);return json.RootElement.TryGetProperty("status",out var status)&&status.GetString()=="confirmed";}
 static IReadOnlyList<AgentTool> BusinessTools(IReadOnlyList<AgentTool> tools)=>tools.Where(t=>t.Name is not("commit_proposal" or "set_conversation_presentation" or "search_tools")).ToArray();
 // Business scripts specify their intended calls; this wrapper discovers missing definitions first.
 // Hide only discovery exchanges from those scripts so their business-step counters remain meaningful.
 static IReadOnlyList<object> BusinessMessages(IReadOnlyList<object> messages)
 {
  var json=messages.Select(m=>JsonSerializer.SerializeToElement(m)).ToArray();
  var ids=json.Where(m=>m.TryGetProperty("tool_calls",out _)).SelectMany(m=>m.GetProperty("tool_calls").EnumerateArray()).Where(c=>c.GetProperty("function").GetProperty("name").GetString()=="search_tools").Select(c=>c.GetProperty("id").GetString()).ToHashSet();
  return messages.Where((m,i)=>!(json[i].TryGetProperty("tool_call_id",out var id)&&ids.Contains(id.GetString()))&&!(json[i].TryGetProperty("tool_calls",out var calls)&&calls.GetArrayLength()>0&&calls.EnumerateArray().All(c=>ids.Contains(c.GetProperty("id").GetString())))).ToArray();
 }
 AgentModelReply Finish(AgentModelReply reply,IReadOnlyList<AgentTool> tools,IReadOnlyList<object> messages)
 {
  var requested=reply.Calls.Count>0?reply.Calls:reply.Call is {} call?[call]:Array.Empty<AgentCall>();
  var missing=requested.Select(c=>c.Name).Where(name=>!tools.Any(t=>t.Name==name)&&!searched.Contains(name)).Distinct().Take(5).ToArray();
  if(missing.Length>0&&tools.Any(t=>t.Name=="search_tools")){
   // An exact-name search may legitimately return nothing; let the adapter reject that original call.
   searched.UnionWith(missing);pendingReply=reply;return new("",new("discovery-"+Guid.NewGuid().ToString("N"),"search_tools",JsonSerializer.Serialize(new{query=string.Join(" ",missing),limit=10})));
  }
  if(reply.Call is null&&(title.Length>0||suggestions?.Count>0)&&tools.Any(t=>t.Name=="set_conversation_presentation")&&!JsonSerializer.Serialize(messages).Contains("\"name\":\"set_conversation_presentation\"")){pendingReply=reply;return new("",new("presentation","set_conversation_presentation",JsonSerializer.Serialize(new{title,suggestions=suggestions??[]})));}
  // Fixtures explicitly request approval of the prepared object, just as a model does.
  if(reply.Call is null&&tools.Any(t=>t.Name=="commit_proposal")){
   var items=messages.Select(m=>JsonSerializer.SerializeToElement(m)).ToArray();var start=Array.FindLastIndex(items,m=>m.GetProperty("role").GetString()=="user");var last=items.Skip(start+1).LastOrDefault(m=>m.TryGetProperty("role",out var r)&&r.GetString()=="tool"&&m.GetProperty("content").GetString()?.Contains("activeProposal")==true);
   if(last.ValueKind!=JsonValueKind.Undefined&&last.GetProperty("content").GetString()?.StartsWith("{")==true){using var json=JsonDocument.Parse(last.GetProperty("content").GetString()!);var receipt=json.RootElement;
    if(receipt.TryGetProperty("status",out var status)&&(status.GetString()=="prepared"||receipt.TryGetProperty("activeProposal",out var active)&&active.ValueKind==JsonValueKind.True))return new("",new("approval-"+Guid.NewGuid().ToString("N"),"commit_proposal",JsonSerializer.Serialize(new{proposalId=receipt.GetProperty("outcome").GetProperty("proposalId"),expectedHash=receipt.GetProperty("proposalHash"),requireConfirmation,confirmationReason})));
   }
  }

  return reply;
 }
 public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>!continueAfterCommit&&Committed(messages)?new("已依据实际工具结果完成保存。"):Finish(TakePending()??await inner.CompleteAsync(c,BusinessMessages(messages),BusinessTools(tools),token),tools,messages);
 public async Task<AgentModelReply> CompleteWithEventsAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,Func<string,Task> delta,Func<AgentNativeEvent,Task> native,CancellationToken token)
 {
  if(!continueAfterCommit&&Committed(messages)){const string answer="已依据实际工具结果完成保存。";await delta(answer);return new(answer);}
  if(TakePending() is {} pending)return Finish(pending,tools,messages);
  // Discovery postpones the scripted reply; emit its commentary only when that reply is delivered.
  var chunks=new List<string>();var reply=await inner.CompleteWithEventsAsync(c,BusinessMessages(messages),BusinessTools(tools),text=>{chunks.Add(text);return Task.CompletedTask;},native,token);
  var result=Finish(reply,tools,messages);if(ReferenceEquals(result,reply))foreach(var chunk in chunks)await delta(chunk);
  return result;
 }
 public Task<AgentModelReply> SummarizeAsync(ModelConnection c,IReadOnlyList<object> messages,CancellationToken token)=>inner.SummarizeAsync(c,messages,token);
 public Task<AgentWebReadResult> ReadWebAsync(ModelConnection c,IReadOnlyList<string> urls,string purpose,Func<AgentNativeEvent,Task> native,CancellationToken token)=>inner.ReadWebAsync(c,urls,purpose,native,token);
}
