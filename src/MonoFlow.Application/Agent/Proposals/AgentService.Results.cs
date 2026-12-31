using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // Model-facing projection only. Stored snapshots and confirmation hashes stay unchanged.
 static JsonElement ModelPreview(AgentProposal p)
 {
  if(p.Operation=="batch"){
   var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(p.PreviewJson)!;var created=plan.Steps.Where(s=>s.Proposal.Operation is "create" or "convert" or "archive_import").Select(s=>s.ResultId).ToHashSet();
   JsonElement Preview(AgentOperationStep step){var preview=ModelPreview(step.Proposal);if(p.State=="confirmed")return preview;var node=JsonNode.Parse(preview.GetRawText())!;
    bool Virtual(string field)=>node[field] is JsonValue value&&value.TryGetValue<Guid>(out var id)&&created.Contains(id);
    if(created.Contains(step.ResultId)||Virtual("id")){if(node["number"] is not null)node["number"]="allocated_after_confirmation";}
    if(Virtual("orderId")&&node["orderNumber"] is not null)node["orderNumber"]="allocated_after_confirmation";
    if(Virtual("contractId")&&node["contractNumber"] is not null)node["contractNumber"]="allocated_after_confirmation";
    return JsonSerializer.SerializeToElement(node,ContextJson);
   }
   return JsonSerializer.SerializeToElement(new{atomic=true,steps=plan.Steps.Select(s=>new{s.Key,s.Tool,s.DependsOn,s.Proposal.Kind,s.Proposal.Operation,resultId=p.State=="confirmed"?(Guid?)s.ResultId:null,version=s.ResultVersion,preview=Preview(s),businessSaved=p.State=="confirmed"})},ContextJson);
  }
  var type=Handler(p).PreviewType;var value=JsonSerializer.Deserialize(p.PreviewJson,type)!;
  if(value is AgentMaintenancePreview maintenance)value=maintenance.ForDisplay();
  var snapshot=JsonSerializer.SerializeToNode(value,value.GetType(),ContextJson)!;
  RemoveDuplicateStorageJson(snapshot);
  var full=JsonSerializer.SerializeToElement(snapshot,ContextJson);
  if(full.TryGetProperty("before",out _)&&full.TryGetProperty("after",out _)){
   var node=JsonNode.Parse(full.GetRawText())!;node.AsObject().Remove("before");node.AsObject().Remove("after");
   node["changes"]=JsonSerializer.SerializeToNode(ChangedFields(full),ContextJson);
   return JsonSerializer.SerializeToElement(node,ContextJson);
  }
  return full;
 }
 static void RemoveDuplicateStorageJson(JsonNode? node)
 {
  if(node is JsonObject obj){foreach(var key in obj.Select(p=>p.Key).ToArray()){if(key.EndsWith("Json",StringComparison.Ordinal)&&obj.ContainsKey(key[..^4]))obj.Remove(key);else RemoveDuplicateStorageJson(obj[key]);}}
  else if(node is JsonArray array)foreach(var item in array)RemoveDuplicateStorageJson(item);
 }
 sealed record ModelFieldChange(string Path,JsonElement Before,JsonElement After);
 static IReadOnlyList<ModelFieldChange> ChangedFields(JsonElement preview)
 {
  if(preview.TryGetProperty("changes",out var existing))return existing.Deserialize<ModelFieldChange[]>(ContextJson)??[];
  var changes=new List<ModelFieldChange>();var empty=JsonSerializer.SerializeToElement<object?>(null);
  void Compare(JsonElement before,JsonElement after,string path)
  {
   if(AgentPreviewValues.Equal(before,after))return;
   // Database JSONB formatting and serializer escaping do not change a stored snapshot.
   if(path.EndsWith("Json",StringComparison.Ordinal)&&before.ValueKind==JsonValueKind.String&&after.ValueKind==JsonValueKind.String){
    try{using var oldJson=JsonDocument.Parse(before.GetString()!);using var newJson=JsonDocument.Parse(after.GetString()!);if(AgentPreviewValues.Equal(oldJson.RootElement,newJson.RootElement))return;}catch(JsonException){}
   }
   if(before.ValueKind==JsonValueKind.Object&&after.ValueKind==JsonValueKind.Object){
    foreach(var key in before.EnumerateObject().Select(p=>p.Name).Union(after.EnumerateObject().Select(p=>p.Name)))
     Compare(before.TryGetProperty(key,out var b)?b:empty,after.TryGetProperty(key,out var a)?a:empty,path.Length==0?key:path+"."+key);
   }else if(before.ValueKind==JsonValueKind.Array&&after.ValueKind==JsonValueKind.Array&&Identified(before)&&Identified(after)){
    var old=before.EnumerateArray().ToDictionary(x=>x.GetProperty("id").ToString());var current=after.EnumerateArray().ToDictionary(x=>x.GetProperty("id").ToString());
    foreach(var id in old.Keys.Union(current.Keys))Compare(old.GetValueOrDefault(id,empty),current.GetValueOrDefault(id,empty),path+"["+id+"]");
    // Identified entities are compared by identity; persisted position fields are compared above.
   }else changes.Add(new(path,before.Clone(),after.Clone()));
  }
  static bool Identified(JsonElement array){var items=array.EnumerateArray().ToArray();return items.All(x=>x.ValueKind==JsonValueKind.Object&&x.TryGetProperty("id",out var id)&&id.ValueKind is JsonValueKind.String or JsonValueKind.Number)&&items.Select(x=>x.GetProperty("id").ToString()).Distinct().Count()==items.Length;}
  if(preview.TryGetProperty("before",out var old)&&preview.TryGetProperty("after",out var current))Compare(old,current,"");
  // Shipment quantities are paired per source order line outside header Before/After.
  if(preview.TryGetProperty("lines",out var lines))foreach(var line in lines.EnumerateArray())
   if(line.TryGetProperty("before",out var b)&&line.TryGetProperty("after",out var a))Compare(b,a,"lines["+line.GetProperty("orderItemId").GetString()+"].quantity");
  return changes;
 }
}
