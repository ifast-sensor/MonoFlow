using MonoFlow.Domain;
namespace MonoFlow.Application;

// A confirmed proposal resumes the same visible reply. Persisted execution turns
// remain separate so their permissions, events and audit trail stay intact.
public sealed class ConversationReplyGroup(AgentTurn first)
{
 public List<AgentTurn> Turns { get; } = [first];
 public AgentTurn First => Turns[0];
 public AgentTurn Last => Turns.LastOrDefault(t=>t.InvokeAgent)??Turns[^1];
 public IEnumerable<AgentTurn> Inputs=>Turns.Where(t=>t.Id!=First.Id&&ConversationTurnMetadata.AppendedTo(t) is not null);
 public string Answer => string.Join("\n\n", Turns.Where(t => t.Answer.Length > 0).Select(t => t.Answer));
 public bool CanDelete(AgentConversation conversation,Guid viewer)
  =>!conversation.Closed&&First.ContinuationProposalId is null&&
    (conversation.OwnerId==viewer||conversation.Kind=="group"&&First.AuthorId==viewer);
 // Deletion follows the proposal chain even when another member spoke between confirmations.
 // Display grouping stays chronological. A hidden/missing source never grants deletion rights.
 public static ConversationReplyGroup? ForDeletion(IReadOnlyList<AgentTurn> turns,IReadOnlyList<AgentProposal> proposals,Guid id)
 {
  var byId=turns.ToDictionary(t=>t.Id);var sources=proposals.ToDictionary(p=>p.Id,p=>p.TurnId);
  AgentTurn? Root(Guid key){var seen=new HashSet<Guid>();while(byId.TryGetValue(key,out var turn)&&seen.Add(key)){if(ConversationTurnMetadata.AppendedTo(turn) is Guid parent){key=parent;continue;}if(turn.ContinuationProposalId is not Guid proposal)return turn;if(!sources.TryGetValue(proposal,out key))return null;}return null;}
  var root=Root(id);if(root is null)return null;var result=new ConversationReplyGroup(root);
  // 多人批次的回复属于发起者；其他成员删除自己的发言，不连带删除该回复。
  var replies=turns.Where(t=>ConversationTurnMetadata.GroupMessageIds(t).Contains(root.Id)&&t.AuthorId==root.AuthorId).Select(t=>t.Id).Append(root.Id).ToHashSet();
  result.Turns.AddRange(turns.Where(t=>t.Id!=root.Id&&Root(t.Id) is {} owner&&replies.Contains(owner.Id)));return result;
 }
 public static IReadOnlyList<ConversationReplyGroup> Build(IReadOnlyList<AgentTurn> turns,IReadOnlyList<AgentProposal> proposals)
 {
  var sources=proposals.ToDictionary(p=>p.Id,p=>p.TurnId);
  var groups=new List<ConversationReplyGroup>();
  foreach(var turn in turns){
   if(ConversationTurnMetadata.AppendedTo(turn) is Guid parent&&groups.FirstOrDefault(g=>g.Turns.Any(t=>t.Id==parent)) is {} owner){owner.Turns.Add(turn);continue;}
   var previous=groups.LastOrDefault();
   if(turn.ContinuationProposalId is Guid proposal&&sources.TryGetValue(proposal,out var source)&&previous is not null&&previous.Turns.Any(t=>t.Id==source))previous.Turns.Add(turn);
   else groups.Add(new(turn));
  }
  return groups;
 }
}
