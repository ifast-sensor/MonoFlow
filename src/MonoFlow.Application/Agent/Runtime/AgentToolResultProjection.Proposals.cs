using System.Text.Json.Nodes;
namespace MonoFlow.Application;

public static partial class AgentToolResultProjection
{
 internal const string ProposalGuidance=
  "已准备，未保存。afterSteps 如有，按步骤 key 列预演状态，后续动作看同一单据最新一步的 availableActions。"+
  "核对范围后按当前授权推进。用户要求的材料暂缺时说明缺项和影响，不用备注代替凭证；可请用户审核已准备部分，关键事实不明时先澄清。"+
  "需要审核且 outcome.approvalRequested=false 时，本回合可用 commit_proposal 发卡（proposalId=outcome.proposalId，expectedHash=proposalHash，requireConfirmation=true），仅请求确认，不保存。";

 // 审核摘要不授权执行。超出预算时整组降级，不能让部分步骤或前几行看起来像全量结果。
 static string ReduceProposal(JsonObject root,JsonObject preview,int maximum)
 {
  var result=Pick(root,"outcome","proposalHash","activeProposal","proposalChanged","requiresUserConfirmation","proposalChange","readback","stepCount","stepIndexOmitted","afterStepsOmitted");
  if(root["afterSteps"] is JsonObject states)result["afterSteps"]=ActionSummary(states);
  result["status"]="prepared";result["businessSaved"]=false;
  result["decisionComplete"]=false;result["resultTruncated"]=true;
  result["guidance"]=ProposalGuidance+"这是审核摘要。范围和缺项清楚时可据此发卡，无需为发卡通读全文。范围不清、步骤索引省略或直接保存前，按 readback 回读完整提案核对。";
  var steps=preview["steps"] as JsonArray;
  if(steps is not null){
   result["stepCount"]=steps.Count;
   result["steps"]=new JsonArray(steps.OfType<JsonObject>().Select(s=>{
    var item=Pick(s,"key","tool","kind","operation","dependsOn");
    if((s["preview"]??s["decision"]) is JsonObject details)item["decision"]=Decision(details);
    return (JsonNode)item;
   }).ToArray());
  }else if(root["stepIndexOmitted"] is null)result["decision"]=Decision(preview["decision"] as JsonObject??preview);
  string Render()=>result.ToJsonString(Json);
  var text=Render();if(text.Length<=maximum)return text;

  // 保留动作、凭证、日期和总数，即使明细或变更对照放不下。
  var decisions=steps is null?[result["decision"]]:result["steps"]!.AsArray().Select(s=>s?["decision"]);
  foreach(var d in decisions.OfType<JsonObject>()){
   foreach(var key in new[]{"lines","changes","payments","quantities"})d.Remove(key);
  }
  text=Render();if(text.Length<=maximum)return text;
  if(result.Remove("afterSteps")){
   result["afterStepsOmitted"]=true;
   text=Render();if(text.Length<=maximum)return text;
  }
  result["guidance"]="摘要不足，请按 readback 回读核对。仅发卡用 commit_proposal，requireConfirmation=true。";
  result.Remove("decision");
  if(result["steps"] is JsonArray index)foreach(var item in index.OfType<JsonObject>())item.Remove("decision");
  text=Render();if(text.Length<=maximum)return text;
  if(result.Remove("steps"))result["stepIndexOmitted"]=true;
  text=Render();if(text.Length<=maximum)return text;
  return Pick(result,"status","businessSaved","decisionComplete","resultTruncated","readback","stepCount","stepIndexOmitted","guidance").ToJsonString(Json);
 }

 static JsonObject ActionSummary(JsonObject states)
 {
  var summary=new JsonObject();
  foreach(var (key,state) in states){
   if(state is not JsonObject step||step["availableActions"] is not JsonArray actions)continue;
   var item=Pick(step,"businessStatus");
   item["availableActions"]=new JsonArray(actions.OfType<JsonObject>()
    .Select(action=>(JsonNode)Pick(action,"key","code","label","requiredFields")).ToArray());
   summary[key]=item;
  }
  return summary;
 }

 static JsonObject Decision(JsonObject preview)
 {
  var summary=Pick(preview,"id","number","name","title","customerId","customerName","orderId","orderNumber","signingPartyId","date","plannedDate",
   "recipient","phone","address","addressReason","carrier","trackingNo","currency","amount","gross","net","tax","negotiatedGross",
   "action","actionLabel","transition","fromStage","toStage","effect","note","fileId","filename","sourceNumber","category","containsPrices","evidenceName",
   "lineCount","changes","payments","quantities");
  if(preview["lines"] is JsonArray lines){
   summary["lineCount"]=lines.Count;
   summary["lines"]=new JsonArray(lines.Select(line=>line is JsonObject row
    ?Pick(row,"position","productCode","productName","specificationId","unit","quantity","unitPrice","grossUnitPrice","gross","deliveryDate")
    :line?.DeepClone()).ToArray());
  }
  return summary;
 }

 static JsonObject Pick(JsonObject source,params string[] names)
 {
  var result=new JsonObject();
  foreach(var name in names)if(source.TryGetPropertyValue(name,out var value))result[name]=value?.DeepClone();
  return result;
 }
}
