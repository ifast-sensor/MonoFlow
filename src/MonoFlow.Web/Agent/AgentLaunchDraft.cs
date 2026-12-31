using MonoFlow.Application;

namespace MonoFlow.Web;
// Kept in the current circuit's WorkspaceDrafts, never in a URL or browser storage.
public sealed record AgentLaunchDraft(Guid ConversationId,string Text)
{
 public static string Key(Guid conversationId)=>$"xiaoyi:launch:{conversationId}";

 public static async Task<Guid> CreateAsync(AgentService agent,WorkspaceDrafts drafts,string text)
 {
  var id=await agent.CreateAsync();
  var key=Key(id);
  drafts.Open(key);
  drafts.Track(key,new AgentLaunchDraft(id,text.Trim()),true);
  return id;
 }
}
