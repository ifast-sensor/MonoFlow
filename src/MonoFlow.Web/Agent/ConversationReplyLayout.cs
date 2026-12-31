using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public sealed record ConversationReplyInput(AgentTurn Message,ConversationReplyGroup Source,bool IsRoot,bool Supplement);
public sealed record ConversationReplyBlock(Guid Id,ConversationReplyGroup? Reply,IReadOnlyList<ConversationReplyInput> Inputs);

// Presentation only: canonical reply groups still own execution and deletion.
public static class ConversationReplyLayout
{
 public static IReadOnlyList<ConversationReplyBlock> Build(IReadOnlyList<AgentTurn> turns,IReadOnlyList<ConversationReplyGroup> groups,Func<ConversationReplyGroup,bool> canReceive)
 {
  var owners=groups.SelectMany(g=>g.Turns.Select(t=>(t.Id,Group:g))).ToDictionary(x=>x.Id,x=>x.Group);
  var replies=groups.Where(g=>g.First.InvokeAgent&&ConversationTurnMetadata.AppendedTo(g.First) is null).ToDictionary(g=>g.First.Id);
  var initial=new Dictionary<Guid,ConversationReplyGroup>();
  foreach(var group in replies.Values.Where(canReceive))
   foreach(var id in group.Turns.SelectMany(ConversationTurnMetadata.GroupMessageIds))initial.TryAdd(id,group);
  var inputs=new Dictionary<Guid,List<ConversationReplyInput>>();
  foreach(var turn in turns)
  {
   if(turn.ContinuationProposalId is not null||ConversationTurnMetadata.IsGroupReply(turn))continue;
   var source=owners[turn.Id];
   if(turn.Id!=source.First.Id&&ConversationTurnMetadata.AppendedTo(turn) is null)continue;
   var parent=ConversationTurnMetadata.AppendedTo(turn)??ConversationTurnMetadata.ReceivedByTurn(turn);
   ConversationReplyGroup? target=null;
   if(!turn.InvokeAgent||ConversationTurnMetadata.AppendedTo(turn) is not null)
   {
    if(parent is Guid id&&ConversationTurnMetadata.InputReceived(turn)&&owners.TryGetValue(id,out var receiver)&&replies.ContainsKey(receiver.First.Id)&&canReceive(receiver))target=receiver;
    else if(parent is null&&initial.TryGetValue(turn.Id,out var initialReceiver))target=initialReceiver;
   }
   var block=target?.First.Id??turn.Id;
   if(!inputs.TryGetValue(block,out var items))inputs[block]=items=[];
   items.Add(new(turn,source,turn.Id==source.First.Id,target is not null&&parent.HasValue));
  }
  // The supplied history order is authoritative, including equal timestamps.
  return turns.Where(t=>replies.ContainsKey(t.Id)||inputs.ContainsKey(t.Id))
   .Select(t=>new ConversationReplyBlock(t.Id,replies.GetValueOrDefault(t.Id),inputs.TryGetValue(t.Id,out var items)?items:[])).ToArray();
 }
}
