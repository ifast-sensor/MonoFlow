using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed class AgentNativeToolResult
{
 public Guid TurnId{get;set;}public int Round{get;set;}public string ProviderItemId{get;set;}="";
 public string Tool{get;set;}="";public string Status{get;set;}="";public string Evidence{get;set;}="";public string SourcesJson{get;set;}="[]";public DateTime ObservedAt{get;set;}
}
public partial interface IWorkspace
{
 Task AppendAgentNativeToolResultAsync(Actor actor,AgentNativeToolResult result);
 Task<IReadOnlyList<AgentNativeToolResult>> AgentNativeToolResultsAsync(Actor actor,Guid turn);
}
public sealed partial class AgentService
{
 Task<bool> RememberNativeToolResult(Guid conversation,Guid turn,int round,AgentNativeEvent item)=>run.AgentWrite(async(db,a)=>
 {
  await Running(db,a,conversation,turn);
  await db.AppendAgentNativeToolResultAsync(a,new(){TurnId=turn,Round=round,ProviderItemId=item.Id,Tool=item.Tool,Status=item.Status,Evidence=item.Evidence,SourcesJson=JsonSerializer.Serialize(item.Sources)});
  return true;
 });
}
