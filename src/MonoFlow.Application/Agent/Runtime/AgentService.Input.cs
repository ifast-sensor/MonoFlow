using System.Text.Json;
using Microsoft.Extensions.AI;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // Called under AgentRunInput's admission gate. The durable message is also the retry identity.
 async Task<ChatMessage?> AppendInputAsync(Guid conversation,Guid turn,AgentRunMessage message,CancellationToken token)
 {
  if(message.StoredGroupMessage)return await AppendGroupInputAsync(conversation,turn,message.Key);
  var text=MessageInput(message.Text,message.Files);var mentions=ConversationMention.Validate(message.Mentions);
  return await run.Write(async(db,a)=>{
   var c=await Access(db,a,conversation);RequireOpen(c);var running=await Running(db,a,conversation,turn);
   mentions=await ValidateMentions(db,a,c,mentions);
   if(running.AuthorId!=a.Id)throw new RuleViolation("只能向本人发起的处理追加指令。");
   var turns=await db.AgentTurnsAsync(a,conversation);var old=turns.SingleOrDefault(t=>t.Id==message.Key);
   if(old is not null){
    await CheckMessageFiles(db,a,conversation,message.Key,message.Files);
    if(old.AuthorId!=a.Id||old.Input!=text||ConversationTurnMetadata.AppendedTo(old)!=turn&&!ConversationTurnMetadata.GroupMessageIds(running).Contains(old.Id)||!ConversationMention.SameTargets(ConversationTurnMetadata.Mentions(old),mentions))throw new RuleViolation("消息标识已被使用。");
    return null;
   }
   if(message.Key==Guid.Empty||turns.Count(t=>ConversationTurnMetadata.AppendedTo(t)==turn)>=100)throw new RuleViolation("本轮补充消息已达上限，请等待本轮结束。");
   var attached=await CommitMessageAttachmentsAsync(db,a,conversation,message.Files,token);
   var added=new AgentTurn{Id=message.Key,ConversationId=conversation,Input=text,AuthorId=a.Id,AuthorName=a.Name,CreatedAt=DateTime.UtcNow,Sequence=c.Kind=="group"?await db.NextConversationSequenceAsync(a,conversation):0,ContextRevision=c.ContextRevision,PolicyJson=JsonSerializer.Serialize(new{appendTo=turn,inputReceived=false,mentions})};
   await db.StartConversationMessageAsync(a,added);await db.AddTurnFilesAsync(a,conversation,added.Id,attached);
   added.Attachments=await db.ConversationTurnFilesAsync(a,conversation,[added.Id]);
   var guard=JsonSerializer.Deserialize<AgentGuard>(running.GuardJson)!;guard.Files.UnionWith(attached);await db.UpdateAgentGuardAsync(a,conversation,guard);
   return new ChatMessage(ChatRole.User,JsonSerializer.Serialize(new{kind="additional_instruction",a.Id,authorName=a.Name,added.CreatedAt,content=text,attachments=added.Attachments,mentions},ContextJson)){MessageId=turn+"/append/"+added.Id};
  });
 }
 static Guid[] AppendedMessageIds(IEnumerable<ChatMessage> messages,Guid turn)=>messages.Select(m=>m.MessageId).Where(id=>id?.StartsWith(turn+"/append/",StringComparison.Ordinal)==true||id?.StartsWith(turn+"/group/",StringComparison.Ordinal)==true).Select(id=>Guid.Parse(id![(id!.LastIndexOf('/')+1)..])).Distinct().ToArray();
}
