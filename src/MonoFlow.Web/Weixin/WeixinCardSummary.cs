using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web.Components.Agent;

namespace MonoFlow.Web;

// Use the same reviewed child cards as the page. Only a complete text rendition can carry an offer.
public sealed class WeixinCardSummary(IServiceProvider services, ILoggerFactory logging)
{
 const int MaxReviewCharacters=3600;
 internal async Task<WeixinConfirmation.Notice> DescribeAsync(AgentProposal proposal)
 {
  if(WeixinConfirmation.Preview(proposal) is {} draft)return draft with{CanConfirm=proposal.ConfirmationBlockedReason.Length==0};
  var parts=new List<string>();
  var complete=true;
  try{
   await using var renderer=new HtmlRenderer(services,logging);
   if(proposal is {Kind:"operations",Operation:"batch"}){
    var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PreviewJson);
    if(plan?.Steps is not {Count:>0} steps)complete=false;
    else{
     var positions=steps.Select((step,index)=>(step.Key,Number:index+1)).ToDictionary(p=>p.Key,p=>p.Number);
     foreach(var step in steps){
      var child=AgentProposalPresentation.DisplayStep(plan,step,"确认后生成");
      var detail=await DescribeCard(renderer,child);
      var depends=step.DependsOn.Length==0?"":"（依赖 "+string.Join("、",step.DependsOn.Select(key=>positions[key]))+"）";
      parts.Add($"{positions[step.Key]}. {detail.Text}{depends}");
      complete&=detail.Complete;
     }
    }
   }else{
    var detail=await DescribeCard(renderer,proposal);
    parts.Add(detail.Text);
    complete=detail.Complete;
   }
  }catch(Exception ex) when(ex is not (OperationCanceledException or OutOfMemoryException)){
   logging.CreateLogger<WeixinCardSummary>().LogWarning("Could not render WeChat review for proposal {Id} ({ErrorType}).",proposal.Id,ex.GetType().Name);
   complete=false;
   parts.Add(Fallback(proposal));
  }
  if(parts.Count==0)parts.Add(Fallback(proposal));
  if(proposal.ConfirmationReason is {Length:>0} reason)parts.Add("核对说明 · "+reason);
  var summary=string.Join("\n\n",parts);
  // Keep a long card readable in a single message. Never bind approval to a shortened review.
  if(summary.Length>MaxReviewCharacters){
   complete=false;
   var perStep=MaxReviewCharacters/parts.Count;
   summary=string.Join("\n",parts.Select(s=>ConversationText.Compact(s,perStep)))+"\n完整明细请打开原卡核对。";
  }
  summary=AddBusinessIdentity(summary,proposal);
  return new(new(proposal.Id,proposal.Hash),summary,complete&&proposal.ConfirmationBlockedReason.Length==0);
 }

 internal static string AddBusinessIdentity(string summary,AgentProposal proposal)
 {
  var title="";var customer="";
  try{
   using var json=JsonDocument.Parse(proposal.PreviewJson);
   title=Identity(json.RootElement,"Title");customer=Identity(json.RootElement,"CustomerName");
  }catch(JsonException){/* A malformed preview can still show the rendered card text. */}
  var facts=new List<string>();
  if(title.Length>0&&!summary.Contains(title,StringComparison.Ordinal))facts.Add("业务标题 · "+title);
  if(customer.Length>0&&!summary.Contains(customer,StringComparison.Ordinal))facts.Add("客户 · "+customer);
  return facts.Count==0?summary:string.Join("\n",facts)+"\n\n"+summary;
 }
 static string Identity(JsonElement root,string name)
 {
  foreach(var source in new[]{root,WeixinConfirmation.PreviewField(root,"After")})
  {
   var value=WeixinConfirmation.PreviewField(source,name);
   if(value.ValueKind==JsonValueKind.String&&value.GetString() is {} raw&&!string.IsNullOrWhiteSpace(raw))return ConversationText.Compact(raw.Trim(),80);
  }
  return "";
 }

 async Task<(string Text,bool Complete)> DescribeCard(HtmlRenderer renderer,AgentProposal proposal)
 {
  if(proposal.Operation=="batch")return (Fallback(proposal),false);
  try{
   var html=await renderer.Dispatcher.InvokeAsync(async()=>{
    var parameters=ParameterView.FromDictionary(new Dictionary<string,object?>{
     [nameof(AgentProposalCard.Proposal)]=proposal,[nameof(AgentProposalCard.ShowControls)]=false
    });
    return (await renderer.RenderComponentAsync<AgentProposalCard>(parameters)).ToHtmlString();
   });
   var text=CardText(html);
   if(text.Length==0)return (Fallback(proposal),false);
   return (text,!Regex.IsMatch(html,@"<(?:input|select|textarea|img|svg|iframe|canvas)\b",RegexOptions.IgnoreCase));
  }catch(Exception ex) when(ex is not (OperationCanceledException or OutOfMemoryException)){
   logging.CreateLogger<WeixinCardSummary>().LogWarning("Could not render WeChat card {Id} ({ErrorType}).",proposal.Id,ex.GetType().Name);
   return (Fallback(proposal),false);
  }
 }

 static string Fallback(AgentProposal proposal){
  var fields=new List<string>{AgentProposalPresentation.Action(proposal)};
  try{
   using var json=JsonDocument.Parse(proposal.PreviewJson);
   foreach(var key in new[]{"Number","SourceNumber","Name","Title","CustomerName","FromStage","ToStage","Effect","Reason"}){
    var value=WeixinConfirmation.PreviewField(json.RootElement,key);
    if(value.ValueKind==JsonValueKind.String&&value.GetString() is {Length:>0} text)fields.Add(ConversationText.Compact(text,100));
   }
   var items=WeixinConfirmation.PreviewField(json.RootElement,"Items");
   if(items.ValueKind==JsonValueKind.Array)fields.Add($"{items.GetArrayLength()} 项记录");
  }catch(JsonException){/* Legacy cards can have no readable preview. */}
  return string.Join(" · ",fields.Distinct())+"，请打开原卡核对详情。";
 }

 // Markup is produced by Razor. Decode data only after removing markup so literal tags in
 // product names, notes and filenames remain visible to the person granting approval.
 static string CardText(string html)
 {
  var spaced=Regex.Replace(html,@"</(?:p|div|section|tr|dd|h[1-6]|summary|li)>|<br\s*/?>","\n",RegexOptions.IgnoreCase);
  var text=Regex.Replace(spaced,@"<[^>]+>"," ");
  return string.Join("\n",text.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
   .Select(line=>Regex.Replace(WebUtility.HtmlDecode(line),@"[^\S\n]+"," ").Trim()).Where(line=>line.Length>0));
 }
}
