using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 // Database-local change token: committed DML advances it transactionally.
 // Reads, rolled-back writes and other databases leave it unchanged.
 public Task<long> CompactAgentReadRevisionAsync()=>One<long>("SELECT public.compact_agent_read_revision()");
 public async Task<string> AgentReadRevisionAsync()=>await One<string>("SELECT public.agent_read_revision()")??"";
 // Keyset pagination counts complete exchanges, so confirmation continuations stay
 // with their original message. The model's full-history query is independent.
 public async Task<AgentTurnPage> AgentTurnsPageAsync(Actor a,Guid conversation,AgentTurnWindow window)
 {
  var source=" FROM agent_turns t JOIN agent_conversations c ON c.company_id=t.company_id AND c.id=t.conversation_id LEFT JOIN users u ON u.id=t.author_id WHERE "+ConversationVisible+" AND "+TurnVisible+" AND c.id=@conversation";
  var boundary=window.Before;var start=window.From;
  var before=boundary is null?"":" AND (t.sequence,t.created_at,t.id)<(@beforeSequence,@beforeTime,@beforeId)";
  object Args(AgentTurnCursor? cursor)=>new{a.CompanyId,viewer=a.Id,conversation,limit=Math.Clamp(window.Limit,1,100),beforeSequence=boundary?.Sequence??0,beforeTime=boundary?.CreatedAt??DateTime.UnixEpoch,beforeId=boundary?.Id??Guid.Empty,sequence=cursor?.Sequence??0,time=cursor?.CreatedAt??DateTime.UnixEpoch,id=cursor?.Id??Guid.Empty};
  // Notification links obey the same membership, join cutoff and deletion checks as history.
  if(start is null&&window.Target is Guid target){
   var message=await One<AgentTurn>("SELECT "+TurnColumns+source+" AND t.id=@target",new{a.CompanyId,viewer=a.Id,conversation,target});
   if(message is not null){
    start=AgentTurnCursor.From(message);
    if(ConversationTurnMetadata.AppendedTo(message) is Guid parent)start=await One<AgentTurnCursor>("SELECT t.sequence,t.created_at,t.id"+source+" AND t.id=@parent",new{a.CompanyId,viewer=a.Id,conversation,parent})??start;
   }
  }
  if(start is null)
  {
   // A continuation whose parent is outside this viewer's history is a visible root.
   var root=" AND (t.continuation_proposal_id IS NULL OR NOT EXISTS(SELECT 1 FROM agent_proposals p JOIN agent_turns parent ON parent.company_id=p.company_id AND parent.id=p.turn_id WHERE p.company_id=t.company_id AND p.id=t.continuation_proposal_id AND parent.conversation_id=t.conversation_id AND "+TurnVisible.Replace("t.","parent.")+"))";
   root+=" AND NOT EXISTS(SELECT 1 FROM agent_turns parent WHERE parent.company_id=t.company_id AND parent.conversation_id=t.conversation_id AND parent.id::text=t.policy_json::jsonb->>'appendTo' AND "+TurnVisible.Replace("t.","parent.")+")";
   var roots=await Query<AgentTurnCursor>("SELECT t.sequence,t.created_at,t.id"+source+before+root+" ORDER BY t.sequence DESC,t.created_at DESC,t.id DESC LIMIT @limit",Args(null));
   start=roots.LastOrDefault();if(start is null)return new([],false);
  }
  var turns=await Query<AgentTurn>("SELECT "+TurnColumns+",u.name AS author_name"+source+before+" AND (t.sequence,t.created_at,t.id)>=(@sequence,@time,@id) ORDER BY t.sequence,t.created_at,t.id",Args(start));
  var hasEarlier=await One<bool>("SELECT EXISTS(SELECT 1"+source+" AND (t.sequence,t.created_at,t.id)<(@sequence,@time,@id))",Args(start));
  return new(turns,hasEarlier);
 }
}
