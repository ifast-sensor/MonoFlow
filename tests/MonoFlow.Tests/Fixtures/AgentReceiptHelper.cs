using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task SetRoundLimit(Fixture f,int rounds)
 {
  var service=new ModelEndpointService(new FixedUser(f.User),f.Db,new Secrets(),new Probe());
  var policy=await service.PolicyAsync();policy.MaximumRounds=rounds;await service.SavePolicyAsync(policy);
 }
 // A model may explain a rejected operation successfully; refusal is a tool result, not a chat crash.
 static void AssertRejectedTurn(AgentConversationView view,string? rejection)
 {
  Assert.Empty(view.Proposals);Assert.Contains(view.Turns.Single().State,new[]{"ready","failed"});
  if(view.Turns.Single().State=="ready")Assert.Contains(rejection,new[]{"needs_input","blocked","invalid_arguments"});
 }
 static string? RejectedReceiptStatus(IReadOnlyList<object> messages)=>ReceiptStatus(messages) is var status&&status is "needs_input" or "blocked" or "invalid_arguments"?status:null;
 static bool PreparedReceipt(IReadOnlyList<object> messages)=>ReceiptStatus(messages)=="prepared";
 static string? ReceiptStatus(IReadOnlyList<object> messages)
 {
  var list=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(list,m=>m.GetProperty("role").GetString()=="user");
  var last=list.Skip(start+1).LastOrDefault(m=>m.GetProperty("role").GetString()=="tool");
  return last.ValueKind!=JsonValueKind.Undefined&&JsonDocument.Parse(last.GetProperty("content").GetString()!).RootElement.TryGetProperty("status",out var status)?status.GetString():null;
 }
}
