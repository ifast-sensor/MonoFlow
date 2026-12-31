using MonoFlow.Application;
using MonoFlow.Domain;

namespace MonoFlow.Web;

public sealed partial class WeixinDelivery
{
 async Task DeliverNotification(WeixinBinding binding,WeixinMessage message,CancellationToken ct)
 {
  var delivery=await agent.ClaimWeixinNotificationAsync(binding.Generation,message.Id,ct);
  if(delivery is null)return;
  var entry=delivery.Entry;
  var title=ConversationText.Compact(entry.Title,100);
  var heading=entry.Source=="scheduled"?entry.Code switch{
   "awaiting_confirmation"=>"自动化任务 · 待确认","failed"=>"自动化任务 · 未完成","missed"=>"自动化任务 · 已错过",_=>"自动化任务 · 已完成"
  }:"新待办 · 指派给你";
  var detail=entry.Source=="scheduled"?"":$"\n单号 · {entry.Number}"+(entry.DueDate is DateOnly date?$"\n截止日期 · {date:yyyy-MM-dd}":"");
  var context=client.Open(delivery.Context);
  try{
   using var feedback=delivery.Proposals.Count>0?typing?.Begin(client,binding,context,ct):null;
   if(delivery.Proposals.Count>0){
    var notices=await DescribeAll(delivery.Proposals);
    detail="\n"+ConfirmationDetails(delivery.Proposals,notices);
   }
   var link=PageLink.CreateUrl(binding.Site,entry.Url);
   await client.TextAsync(binding,context,message.Id,$"{heading}\n{title}{detail}\n\n打开易单查看：\n{link}",ct);
  }catch(Exception ex)when(IsTransport(ex,ct)){
   await TransportFailure(binding,message with{Phase="notification_sending"},ex);return;
  }
  await db.RunBusinessAsync(w=>w.AcknowledgeWeixinNotificationAsync(binding.Id,message.Id));
 }
}
