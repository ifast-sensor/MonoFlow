using System.Text.Json;
using Microsoft.Extensions.AI;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // 在当前运行身份下核验共同可见性；内容和作者只取自已经落库的群消息。
 async Task<ChatMessage?> AppendGroupInputAsync(Guid conversation,Guid turn,Guid message)=>await run.Write(async(db,a)=>{
  var c=await Group(db,a,conversation);RequireOpen(c);var running=await Running(db,a,conversation,turn);
  var messages=await db.AgentTurnsAsync(a,conversation);var added=messages.SingleOrDefault(t=>t.Id==message&&!t.InvokeAgent)??throw new RuleViolation("群消息不存在或不可访问。");
  if(ConversationTurnMetadata.ReceivedByTurn(added) is not null||ConversationTurnMetadata.GroupMessageIds(running).Contains(message))return null;
  // 保存和启动之间可能交错；只排除已经归入某次群回复的消息，不依赖启动时间判断。
  if(messages.Any(t=>ConversationTurnMetadata.GroupMessageIds(t).Contains(message)))return null;
  if(messages.Count(t=>ConversationTurnMetadata.ReceivedByTurn(t)==turn)>=100)throw new RuleViolation("本轮补充消息已达上限，将在后续处理。","group_input_limit");
  var members=await db.ConversationMembersAsync(a,conversation);if(!members.Any(m=>m.Id==added.AuthorId&&m.Active))throw new RuleViolation("消息发送人已不在群聊中。");
  var audience=await Audience(db,a,c);if(!(await AuthorizedHistory(db,a,c,audience,[added])).Any())throw new RuleViolation("群消息不在共同可见范围。");
  added.Attachments=await db.ConversationTurnFilesAsync(a,conversation,[message]);
  var guard=JsonSerializer.Deserialize<AgentGuard>(running.GuardJson)!;guard.Files.UnionWith(added.Attachments.Select(f=>f.Id));foreach(var viewer in audience)await CheckGuard(db,viewer,guard);
  if(!await db.BindGroupInputAsync(a,conversation,turn,message))return null;
  await db.UpdateAgentGuardAsync(a,conversation,guard);
  return new ChatMessage(ChatRole.User,JsonSerializer.Serialize(new{kind="group_discussion",added.Id,added.AuthorId,added.AuthorName,added.CreatedAt,added.Sequence,content=added.Input,attachments=added.Attachments,mentions=ConversationTurnMetadata.Mentions(added),scope="群成员补充；不改变本轮发起人、执行人或其权限。"},ContextJson)){MessageId=turn+"/group/"+message};
 });
}
