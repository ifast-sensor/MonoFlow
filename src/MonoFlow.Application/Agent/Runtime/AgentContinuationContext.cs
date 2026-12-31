using MonoFlow.Domain;
namespace MonoFlow.Application;

// 接续按提案来源恢复依据；普通聊天仍只携带有限的近期工作记录。
internal static class AgentContinuationContext
{
 internal static IReadOnlyList<AgentTurn> SelectSourceTurns(IReadOnlyList<AgentTurn> history,IReadOnlyList<AgentProposal> proposals,AgentProposal? anchor=null)
 {
  var visible=history.ToDictionary(t=>t.Id);var origins=proposals.ToDictionary(p=>p.Id,p=>p.TurnId);var selected=new HashSet<Guid>();
  Guid Add(Guid id){var seen=new HashSet<Guid>();while(visible.TryGetValue(id,out var turn)&&seen.Add(id)){selected.Add(id);if(turn.ContinuationProposalId is not Guid proposal||!origins.TryGetValue(proposal,out var source)||!visible.ContainsKey(source))break;id=source;}return id;}
  void AddRecent(IEnumerable<AgentTurn> turns){var roots=new HashSet<Guid>();foreach(var turn in turns.Where(t=>t.InvokeAgent).Reverse().Take(16)){roots.Add(Add(turn.Id));if(roots.Count>=3)break;}}
  AddRecent(history);
  // 提案可能沿用上一轮查询；恢复准备该卡时的工作范围，不只读 prepare 所在回合。
  if(anchor is not null&&visible.ContainsKey(anchor.TurnId)){Add(anchor.TurnId);AddRecent(history.TakeWhile(t=>t.Id!=anchor.TurnId).Append(visible[anchor.TurnId]));}
  return history.Where(t=>selected.Contains(t.Id)).ToArray();
 }
 internal static async Task<IReadOnlyList<AgentToolResult>> LoadEvidenceAsync(IWorkspace db,Actor actor,IReadOnlyList<AgentTurn> turns)
 {
  var receipts=new List<AgentToolResult>();
  foreach(var turn in turns)receipts.AddRange(await db.AgentToolResultsAsync(actor,turn.Id,includeResults:true));
  return receipts.DistinctBy(r=>(r.TurnId,r.Round)).OrderBy(r=>r.ObservedAt).ThenBy(r=>r.Round).ToArray();
 }
 // 已结束提案只带近期状态，旧结果可通过原回合回查；待确认卡不因聊天被隐藏。
 internal static IReadOnlyList<AgentProposal> WorkingProposals(IReadOnlyList<AgentProposal> proposals,AgentProposal? anchor=null)
 {
  var recent=proposals.Where(p=>p.State!="pending").TakeLast(8).Select(p=>p.Id).ToHashSet();
  return proposals.Where(p=>p.State=="pending"||p.Id==anchor?.Id||recent.Contains(p.Id)).ToArray();
 }
}
