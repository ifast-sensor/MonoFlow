using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 sealed record CommitResult(string Key,string Kind,string Operation,string OperationState,Guid? ResultId,string Number,long? Version)
 {
  [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
  public object? BusinessState{get;init;}
  [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
  public OperationResult? Output{get;init;}
 }
 // 单项和组合操作共用执行回执；版本来自保存后的记录，未知时留空。
 static async Task<string> BuildCommitReceipt(IWorkspace db,Actor actor,AgentProposal completed,bool alreadySaved)
 {
  CommitResult Result(string key,AgentProposal p,long? version,OperationResult? output=null)=>new(key,p.Operation=="convert"?"order":p.Kind,p.Operation,p.State,p.ResultId,p.ResultNumber,version is >0?version:null){Output=output,BusinessState=output?.BusinessState};
  CommitResult[] results;
  if(completed.Kind=="operations")results=JsonSerializer.Deserialize<AgentOperationsPlan>(completed.PreviewJson)!.Steps.Select(s=>Result(s.Key,s.Proposal,s.ResultVersion,s.OutputJson is null?null:JsonSerializer.Deserialize<OperationResult>(s.OutputJson,ContextJson))).ToArray();
  else{
   long? version=null;OperationResult? output=null;
   // 重复提交只重放成功状态，不能把后来修改的版本伪装成本次执行结果。
   if(!alreadySaved&&completed.ResultId is Guid id&&completed.Operation is not ("share" or "body_output" or "image" or "attachment_remove" or "attachment_receipt")){
    var kind=completed.Operation=="convert"?"order":completed.Kind;
    if(kind is "customer" or "product" or "quotation" or "order" or "contract" or "shipment" or "loan" or "category"){output=await ObserveOperationResult(db,actor,actor,completed.ConversationId,completed,id);version=output.Version;}
   }
   results=[Result("result",completed,version,output)];
  }
  return JsonSerializer.Serialize(new{status="confirmed",businessSaved=true,replayed=alreadySaved,statusMeaning="confirmed 表示提案已执行；单据业务状态以 results[].businessState.businessStatus 为准。重复提交仅重放成功记录，不提供当前状态。",proposalId=completed.Id,resultId=completed.ResultId,results},ContextJson);
 }
 // 仅替换已保存对象的旧引用；新身份和 SKU 来自服务器执行回执，沿用版本校验。
 static void ObserveCommitResult(AgentTurnReferences references,JsonElement receipt)
 {
  if(receipt.TryGetProperty("replayed",out var replayed)&&replayed.ValueKind==JsonValueKind.True)return;
  if(!receipt.TryGetProperty("businessSaved",out var saved)||saved.ValueKind!=JsonValueKind.True||!receipt.TryGetProperty("results",out var results))return;
  foreach(var result in results.EnumerateArray()){
   if(!result.TryGetProperty("resultId",out var identity)||identity.ValueKind!=JsonValueKind.String||!identity.TryGetGuid(out var id))continue;
   var kind=result.GetProperty("kind").GetString();if(kind is not ("product" or "customer"))continue;
   var key=kind+"/"+id;long version=result.TryGetProperty("version",out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var observed)?observed:0;
   if(version>0&&references.Versions.GetValueOrDefault(key)>version)continue;
   var codes=kind=="product"?references.Products:references.Customers;
   foreach(var code in codes.Where(p=>p.Value==id).Select(p=>p.Key).ToArray())codes.Remove(code);
   if(kind=="product")foreach(var code in references.Skus.Where(p=>p.Value.Product==id).Select(p=>p.Key).ToArray())references.Skus.Remove(code);
   if(version>0)references.Versions[key]=version;
   if(result.TryGetProperty("output",out var output)&&output.ValueKind==JsonValueKind.Object){
    if(output.TryGetProperty("code",out var code)&&code.ValueKind==JsonValueKind.String)codes[code.GetString()!]=id;
    if(kind=="product"&&output.TryGetProperty("specifications",out var skus)&&skus.ValueKind==JsonValueKind.Array)
     foreach(var sku in skus.EnumerateArray())if(sku.TryGetProperty("active",out var active)&&active.ValueKind==JsonValueKind.True)
      references.Skus[sku.GetProperty("code").GetString()!]=(id,sku.GetProperty("id").GetGuid(),sku.GetProperty("version").GetInt64());
   }
  }
 }
}
