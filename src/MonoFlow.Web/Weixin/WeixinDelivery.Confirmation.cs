using MonoFlow.Application;
using MonoFlow.Domain;

namespace MonoFlow.Web;

public sealed partial class WeixinDelivery
{
 async Task DeliverWelcome(WeixinBinding binding,WeixinMessage message,CancellationToken ct)
 {
  if(message.ExternalId!="pair/"+binding.Generation){await Finish(binding,message);return;}
  const string welcome="已连接易单。可以给小易发消息、照片和文件了。";
  var context=client.Open(message.Payload);
  var receipts=await db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id));
  if(receipts is [{Phase:"receipt"} receipt]&&WeixinConfirmation.ReadReceipt(client,receipt) is {Offer:{} previous} original&&previous.Generation!=binding.Generation){
   var view=await agent.GetAsync(binding.ConversationId,new(Target:original.Turn),recoverExpired:!runs.IsRunning(binding.ConversationId));
   var proposal=view.Proposals.SingleOrDefault(p=>p.Id==receipt.ProposalId&&p.TurnId==original.Turn&&p.HasConfirmationCard());
   if(proposal is not null&&view.Turns.Any(t=>t.Id==original.Turn&&!t.ContentRestricted)){
    WeixinConfirmation.Offer? offer=null;
    async Task SendSummary(){
     using var feedback=typing?.Begin(client,binding,context,ct);
     var notice=await cards.DescribeAsync(proposal);
     var allowReply=!receipt.WebConfirmationOnly&&notice.CanConfirm;
     var link=TurnLink(binding,original.Turn);
     await Send(binding,context,message.Id,ReplyWithConfirmation(welcome,link,[proposal],[notice],allowReply),ct);
     if(allowReply)offer=notice.Delivered(binding.Generation);
    }
    await SendWithResults(binding,message,SendSummary,(w,sent)=>
     sent&&offer is not null?w.RefreshWeixinReceiptAsync(receipt.Id,Pack(original with{Context=context,Offer=offer})):Task.CompletedTask,ct);
    return;
   }
  }
  await Send(binding,context,message.Id,welcome,ct);
  await Finish(binding,message);
 }

 static string TurnLink(WeixinBinding binding,Guid turn)=>PageLink.CreateUrl(binding.Site,$"/xiaoyi/{binding.ConversationId}?message={turn}");

 async Task<AgentProposal[]> PendingNoticesForReply(WeixinBinding binding,AgentTurn reply,AgentConversationView view,WeixinMessage message,IReadOnlyList<WeixinMessage> receipts)
 {
  var pending=new List<AgentProposal>();
  foreach(var target in PendingConfirmationNotice.For(reply)){
   // A reconnect welcome can deliver this exact summary while the inbound message waits.
   if(receipts is [{WebConfirmationOnly:false} receipt]&&message.ReceivedAt is DateTime received&&
      WeixinConfirmation.ReadReceipt(client,receipt)?.Offer is {} offer&&offer.Generation==binding.Generation&&
      offer.Target.ProposalId==target.ProposalId&&offer.Target.ExpectedHash==target.Hash&&
      offer.DeliveredAt>binding.LastNotificationAt&&offer.DeliveredAt>=new DateTimeOffset(received.ToUniversalTime()).ToUnixTimeMilliseconds())continue;
   var original=view.Turns.Any(t=>t.Id==target.TurnId)?view:await agent.GetAsync(binding.ConversationId,new(Target:target.TurnId),recoverExpired:false);
   if(original.Turns.Any(t=>t.Id==target.TurnId&&t.State=="ready"&&!t.ContentRestricted)&&
      original.Proposals.SingleOrDefault(p=>p.Id==target.ProposalId&&p.TurnId==target.TurnId&&p.Hash==target.Hash)
       is {} proposal&&proposal.HasConfirmationCard())
    pending.Add(proposal);
  }
  return pending.ToArray();
 }

 async Task<List<WeixinConfirmation.Notice>> DescribeAll(IReadOnlyList<AgentProposal> proposals)
 {
  var notices=new List<WeixinConfirmation.Notice>(proposals.Count);
  foreach(var proposal in proposals)notices.Add(await cards.DescribeAsync(proposal));
  return notices;
 }

 internal static string ReplyWithConfirmation(string reply,string link,IReadOnlyList<AgentProposal> awaiting,IReadOnlyList<WeixinConfirmation.Notice> notices,bool allowReply)
 {
  if(awaiting.Count==0)return reply+"\n查看本轮："+link;
  var instruction=allowReply&&notices is [{CanConfirm:true}]?"核对无误，可直接用自己的话回复，也可以发语音转文字确认。":"请在易单原卡核对后确认。";
  return $"待确认 · {awaiting.Count} 张卡\n{ConfirmationDetails(awaiting,notices)}\n{instruction}\n\n在易单查看这次操作的明细：\n{link}\n\n{reply}";
 }
 static string ConfirmationDetails(IReadOnlyList<AgentProposal> awaiting,IReadOnlyList<WeixinConfirmation.Notice> notices)
 {
  var parts=awaiting.Zip(notices,(proposal,notice)=>{
   var title=awaiting.Count==1?"":WeixinConfirmation.PreviewTitle(proposal);
   var heading="• "+AgentProposalPresentation.Action(proposal)+(title.Length==0?"":" · "+title);
   var text=awaiting.Count==1?notice.Summary:ConversationText.Compact(notice.Summary,Math.Max(80,1800/awaiting.Count));
   return heading+"\n"+text;
  });
  return string.Join("\n",parts);
 }
}
