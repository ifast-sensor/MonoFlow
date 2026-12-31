using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;

namespace MonoFlow.Web;

internal static class WeixinConfirmation
{
 internal sealed record Offer(MessageConfirmationTarget Target,long DeliveredAt,Guid Generation);
 internal sealed record Notice(MessageConfirmationTarget Target,string Summary,bool CanConfirm=true)
 {
  internal Offer Delivered(Guid generation)=>new(Target,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),generation);
 }

 // Ordinary commercial drafts have a compact structured preview.
 internal static Notice? Preview(AgentProposal proposal)
 {
  if(proposal.Operation!="create")return null;
  try
  {
   var summary=proposal.Kind switch
   {
    "quotation" or "order"=>JsonSerializer.Deserialize<AgentQuotePreview>(proposal.PreviewJson) is {Totals:not null,Lines:not null} draft
     ?DraftSummary(draft.CustomerName,draft.Title,draft.Date,draft.Totals.Gross,draft.Lines.Count):null,
    "contract"=>JsonSerializer.Deserialize<AgentContractPreview>(proposal.PreviewJson) is {Amount:decimal amount,Lines:not null} contract
     ?DraftSummary(contract.CustomerName,contract.Title,contract.Date,amount,contract.Lines.Count,contract.Currency):null,
    _=>null
   };
   return summary is null?null:new(new(proposal.Id,proposal.Hash),summary);
  }
  catch(JsonException){return null;}
 }

 static string? DraftSummary(string customer,string? title,DateOnly date,decimal amount,int lines,string currency="CNY")
 {
  if(string.IsNullOrWhiteSpace(customer)||date==default||lines==0||string.IsNullOrWhiteSpace(currency))return null;
  var compactTitle=CompactTitle(title);
  var heading=compactTitle.Length>0?$"业务标题 · {compactTitle}\n":"";
  return FormattableString.Invariant($"{heading}客户 · {ConversationText.Compact(customer,80)}\n单据日期 · {date:yyyy-MM-dd}\n含税总额 · {amount:0.00} {currency} · {lines} 行明细");
 }

 internal static string PreviewTitle(AgentProposal proposal)
 {
  try
  {
   using var json=JsonDocument.Parse(proposal.PreviewJson);
   var preview=json.RootElement;
   var title=PreviewField(PreviewField(preview,"After"),"Title");
   if(title.ValueKind==JsonValueKind.Undefined)title=PreviewField(preview,"Title");
   return title.ValueKind==JsonValueKind.String?CompactTitle(title.GetString()):"";
  }
  catch(JsonException){return "";}
 }

 internal static JsonElement PreviewField(JsonElement element,string name)
 {
  if(element.ValueKind==JsonValueKind.Object)
   foreach(var field in element.EnumerateObject())
    if(string.Equals(field.Name,name,StringComparison.OrdinalIgnoreCase))return field.Value;
  return default;
 }

 static string CompactTitle(string? title)=>title is null?"":ConversationText.Compact(title,80);

 internal static WeixinDelivery.Envelope? ReadReceipt(WeixinClient client,WeixinMessage row)
 {
  if(row.Payload.Length==0)return null;
  try{return JsonSerializer.Deserialize<WeixinDelivery.Envelope>(client.Open(row.Payload));}
  catch(Exception ex)when(ex is JsonException or FormatException or CryptographicException){return null;}
 }

 internal static MessageConfirmationTarget? Match(WeixinClient client,IReadOnlyList<WeixinMessage> notices,JsonElement message,Guid generation,long lastNotificationAt=0)
 {
  if(notices.Count!=1||notices[0].WebConfirmationOnly||notices[0].Phase!="receipt"||!long.TryParse(WeixinClient.Field(message,"create_time_ms"),NumberStyles.None,CultureInfo.InvariantCulture,out var sent))return null;
  var items=message.GetProperty("item_list");
  foreach(var item in items.EnumerateArray())
   if(item.ValueKind!=JsonValueKind.Object||item.TryGetProperty("ref_msg",out _)||
      !(item.TryGetProperty("text_item",out _)||item.TryGetProperty("voice_item",out _)))return null;
  var row=notices[0];
  var offer=ReadReceipt(client,row)?.Offer;
  return offer is not null&&offer.Generation==generation&&row.ProposalId==offer.Target.ProposalId&&offer.DeliveredAt>lastNotificationAt&&sent>=offer.DeliveredAt?offer.Target:null;
 }
}
