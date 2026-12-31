using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 // Simulated business records, document counters, events and audit entries roll back.
 // Customer codes are allocated separately and frozen in the proposal, so later $refs stay stable.
 public async Task<T> PreviewAgentOperationsAsync<T>(Actor a,Guid turn,Func<Task<T>> work)
 {
  await Execute("SAVEPOINT agent_operations_preview");
  try{await ClearAgentPreviewProposalAsync(a,turn);return await work();}
  finally{await Execute("ROLLBACK TO SAVEPOINT agent_operations_preview; RELEASE SAVEPOINT agent_operations_preview");}
 }
 public Task ClearAgentPreviewProposalAsync(Actor a,Guid turn)=>Execute("DELETE FROM agent_proposals WHERE company_id=@CompanyId AND turn_id=@turn AND state IN ('pending','superseded')",new{a.CompanyId,turn});
 public Task SaveAgentOperationsResultAsync(Actor a,Guid proposal,string json)=>Execute("UPDATE agent_proposals SET preview_json=@json WHERE company_id=@CompanyId AND id=@proposal AND state='pending'",new{a.CompanyId,proposal,json});
}
