using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;

namespace MonoFlow.Web;

public sealed partial class WeixinDelivery
{
 static readonly TimeSpan AttachmentWindow=TimeSpan.FromSeconds(5);
 WeixinInput ReadInput(WeixinMessage message)=>JsonSerializer.Deserialize<WeixinInput>(client.Open(message.Payload))!;
 string PackInput(WeixinInput input)=>client.Seal(JsonSerializer.Serialize(input));
 static bool DescriptionOnly(WeixinInput input)=>input.Files.Length==0&&!string.IsNullOrWhiteSpace(input.Text);
 static bool AttachmentOnly(WeixinInput input)=>input.Files.Length>0&&string.IsNullOrWhiteSpace(input.Text);

 async Task SubmitInputAsync(WeixinBinding binding,AgentRunIdentity identity,WeixinMessage message,CancellationToken ct)
 {
  if(runs.IsRunning(binding.ConversationId))return;
  var input=ReadInput(message);
  try{
   var saved=await agent.OwnMessageAsync(binding.ConversationId,message.Id);
   if(saved is not null&&ConversationTurnMetadata.AppendedTo(saved) is not null){
    await Finish(binding,message);
    return;
   }
   if(saved is null){
    if(message.WebConfirmationOnly)input=input with{Confirmation=null,ConfirmationGeneration=null};
    if(input.Confirmation is not null&&input.ConfirmationGeneration!=binding.Generation){
     await Send(binding,input.Context,message.Id,"微信连接已更新。请核对新收到的摘要后再回复确认，也可以打开易单确认卡。",ct);
     await Finish(binding,message);
     return;
    }
    if(await WaitForAttachmentPairAsync(binding,message,input))return;
    using var files=input.Files.Length==0?new WeixinClient.IncomingFiles():await db.QueryAsync(w=>client.RestoreFilesAsync(w,message.Id,input.Files,ct));
    await runs.SendAsync(identity with{WeixinConfirmation=input.Confirmation},binding.ConversationId,new(message.Id,input.Text,true,binding.UserId,files.Uploads),false,ct);
   }
  }catch(RuleViolation ex)when(ex.Code is not ("maintenance_busy" or "data_conflict")){
   if(!await agent.MessageSavedAsync(binding.ConversationId,message.Id)){
    if(runs.IsRunning(binding.ConversationId)||ex.Code=="agent_busy"){await Change(binding,message,w=>w.DelayWeixinMessageAsync(message.Id,15));return;}
    await Send(binding,input.Context,message.Id,ex.Message,ct);
    await Finish(binding,message);
    return;
   }
  }
  await Finish(binding,message,"answer",Pack(new(input.Context,message.Id,HasFiles:input.Files.Length>0)));
 }

 // Only combine two adjacent messages with complementary contents. Keep the attachment row
 // as the turn identity because its staged chunks are encrypted against that row's ID.
 async Task<bool> WaitForAttachmentPairAsync(WeixinBinding binding,WeixinMessage message,WeixinInput input)
 {
  if(message.ReceivedAt is not DateTime received||!(DescriptionOnly(input)||AttachmentOnly(input)))return false;
  var until=received+AttachmentWindow;
  return await db.RunBusinessAsync(async w=>{
   if(!await w.LockWeixinMessageAsync(binding.Generation,message.Id,"input"))return true;
   var next=await w.NextWeixinInputAsync(binding.Id,message.Id);
   if(next is null)return DateTime.UtcNow<until;
   if(next.ReceivedAt is not DateTime nextReceived||nextReceived>until||next.Phase is not ("media" or "input"))return false;
   if(next.Phase=="media"){
    var raw=JsonSerializer.Deserialize<JsonElement>(client.Open(next.Payload));
    return DescriptionOnly(input)&&string.IsNullOrWhiteSpace(WeixinClient.MessageText(raw));
   }

   var other=ReadInput(next);
   var attachmentFirst=AttachmentOnly(input)&&DescriptionOnly(other);
   if(!attachmentFirst&&!(DescriptionOnly(input)&&AttachmentOnly(other)))return false;
   var attachment=attachmentFirst?message:next;
   var description=attachmentFirst?next:message;
   var combined=(attachmentFirst?input:other) with{Text=(attachmentFirst?other:input).Text,Context=other.Context.Length>0?other.Context:input.Context,Confirmation=null,ConfirmationGeneration=null};
   if(!await w.LockWeixinMessageAsync(binding.Generation,next.Id,"input"))return true;
   await w.FinishWeixinMessageAsync(attachment.Id,"input",PackInput(combined));
   await w.FinishWeixinMessageAsync(description.Id,"done","");
   return true;
  });
 }

 async Task AppendDescriptionAsync(WeixinBinding binding,AgentRunIdentity identity,WeixinMessage message,Envelope answer,CancellationToken ct)
 {
  var next=await db.QueryAsync(w=>w.NextWeixinInputAsync(binding.Id,message.Id));
  if(next?.Phase!="input"||next.ReceivedAt is null)return;
  var input=ReadInput(next);
  if(!DescriptionOnly(input)||input.Confirmation is not null)return;
  var saved=await agent.OwnMessageAsync(binding.ConversationId,next.Id);
  if(saved is null){
   var description=new ConversationComposerSubmission(next.Id,input.Text,true,binding.UserId,[]);
   if(!await runs.TryAppendAsync(identity,binding.ConversationId,answer.Turn,description,ct))return;
  }else if(ConversationTurnMetadata.AppendedTo(saved)!=answer.Turn)return;
  await Finish(binding,next);
 }
}
