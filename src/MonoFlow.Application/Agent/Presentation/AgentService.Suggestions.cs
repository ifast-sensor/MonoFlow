using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static async Task<bool> CanSuggestWithin(IWorkspace db,Actor actor,AgentConversation conversation,AgentTurn turn,IReadOnlyList<AgentProposal> proposals)
 {
  if(!await CanReadTurn(db,actor,turn,proposals))return false;
  if(conversation.Kind!="group")return true;
  var audience=await Audience(db,actor,conversation);
  if(conversation.ContextRevision!=turn.ContextRevision||AudienceStamp(audience)!=turn.AudienceStamp)return false;
  foreach(var viewer in audience)if(!await CanReadTurn(db,viewer,turn,proposals))return false;
  return true;
 }
 async Task SaveReplyExtras(Guid conversation,Guid turn,int sequence,ConversationPresentation reply,Func<AgentProgressEvent,Task>? progress)
 {
  try{
   AgentProgressEvent? item=null;
   var saved=await run.AgentWrite(async(db,a)=>{
    var c=await Access(db,a,conversation);var current=(await db.AgentTurnsAsync(a,conversation)).LastOrDefault();
    if(c.Archived||current?.Id!=turn||current.State!="ready"||!await CanSuggestWithin(db,a,c,current,await db.AgentProposalsAsync(a,conversation)))return false;
    if(reply.Title.Length>0&&current.ContinuationProposalId is null&&c.Kind=="private")await db.GenerateAgentConversationTitleAsync(a,conversation,turn,reply.Title);
    if(reply.Suggestions.Count>0){item=new(turn,sequence,0,"suggestions","","","completed"){Suggestions=reply.Suggestions};await db.AppendAgentEventAsync(a,item);}
    return true;
   });
   if(saved&&item is not null&&progress is not null)await progress(item);
  }catch(Exception ex)when(ex is not OutOfMemoryException){/* Optional metadata must not invalidate a saved answer. */}
 }
}
