using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 internal static void RequireOpen(AgentConversation c){if(c.Archived)throw new RuleViolation("会话已归档，请恢复后继续。");}
 public Task<bool> IsArchivedAsync(Guid id)=>run.Read(async(db,a)=>(await db.AgentConversationAsync(a,id)??throw new RuleViolation("对话不存在或不可访问。")).Archived);
 static async Task<AgentConversation> PersonalOwner(IWorkspace db,Actor a,Guid id)
 {
  RequireSession(a);var c=await db.AgentConversationAsync(a,id)??throw new RuleViolation("对话不存在或不可访问。");
  if(c.Kind!="private"||c.OwnerId!=a.Id)throw new RuleViolation("只能管理本人的个人会话。");return c;
 }
 public Task SetConfirmationModeAsync(Guid id,string mode)=>run.Write(async(db,a)=>{
  if(mode is not("manual" or "automatic"))throw new RuleViolation("确认方式无效。");
  var c=await Access(db,a,id);RequireOpen(c);await db.RecoverAgentTurnsAsync(a,id);
  if(await db.AgentConversationRunningAsync(a,id))throw new RuleViolation("请等待本轮结束或停止后再切换确认方式。");
  if(c.ConfirmationMode!=mode)await db.SetAgentConfirmationModeAsync(a,id,mode);
  // Keep native approval state: changing the preference must neither approve nor discard old proposals.
  return true;
 });
 public Task RenameAsync(Guid id,string title)=>run.Write(async(db,a)=>{await PersonalOwner(db,a,id);title=Rules.Required(title,"会话名称",80);if(title.Any(char.IsControl))throw new RuleViolation("会话名称不能包含换行或控制字符。");await db.RenameAgentConversationAsync(a,id,title);return true;});
 public Task ArchiveAsync(Guid id)=>run.Write(async(db,a)=>
 {
  var c=await PersonalOwner(db,a,id);if(c.Archived)return true;await db.RecoverAgentTurnsAsync(a,id);
  if(await db.AgentConversationRunningAsync(a,id))throw new RuleViolation("小易正在处理，请停止或等待本轮结束后归档。");
  await db.SaveAgentFrameworkStateAsync(a,id,"","");await db.SupersedeAgentProposalsAsync(a,id);await db.ArchiveAgentConversationAsync(a,id,true);return true;
 });
 public Task RestoreAsync(Guid id)=>run.Write(async(db,a)=>
 {
  var c=await PersonalOwner(db,a,id);if(!c.Archived)return true;
  await db.SaveAgentFrameworkStateAsync(a,id,"","");await db.SupersedeAgentProposalsAsync(a,id);await db.ArchiveAgentConversationAsync(a,id,false);return true;
 });
 public Task DeleteAsync(Guid id,bool clearMemories=false)=>run.Write(async(db,a)=>
 {
  RequireSession(a);var c=await db.PersonalAgentConversationAsync(a,id)??throw new RuleViolation("只能删除本人的个人会话。");
  if(c.Closed)return true;
  await db.RecoverAgentTurnsAsync(a,id);
  if(await db.AgentConversationRunningAsync(a,id))throw new RuleViolation("小易正在处理，请停止或等待本轮结束后删除。");
  await db.SaveAgentFrameworkStateAsync(a,id,"","");await db.SupersedeAgentProposalsAsync(a,id);if(clearMemories)await db.ClearMemoriesAsync(a,id);await db.DeleteAgentConversationAsync(a,id);return true;
 });
 public Task DeleteExchangeAsync(Guid conversation,Guid turn)=>run.Write(async(db,a)=>
 {
  RequireSession(a);await db.LockOpenArtifactConversationAsync(a,conversation);
  var c=await db.AgentConversationAsync(a,conversation)??throw new RuleViolation("对话不存在或不可访问。");await db.RecoverAgentTurnsAsync(a,conversation);
  var turns=await db.AgentTurnsAsync(a,conversation);
  if(turns.Any(t=>t.State=="running"))throw new RuleViolation("小易正在处理，请停止或等待本轮结束后删除。");
  var group=ConversationReplyGroup.ForDeletion(turns,await db.AgentProposalsAsync(a,conversation),turn)??throw new RuleViolation("本轮对话不存在或已删除。");
  if(!group.CanDelete(c,a.Id))throw new RuleViolation("只能删除自己发起的对话，群主可删除群内可见对话。");
  await db.SaveAgentFrameworkStateAsync(a,conversation,"","");await db.DeleteAgentExchangeAsync(a,conversation,group.Turns.Select(t=>t.Id).ToArray());return true;
 });
}
