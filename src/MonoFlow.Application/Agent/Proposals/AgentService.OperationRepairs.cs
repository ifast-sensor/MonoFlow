using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 const int MaximumRepairChanges=64;
 // A failure receipt exposes a repair position only when the failed step and field are known.
 // The next call can then submit only changed fields instead of repeating the whole group.
 static object? OperationRepairHint(string tool,Guid turn,string arguments,int round,string? path,object? context,string? reason)
 {
  if(tool!="prepare_operations"||string.IsNullOrEmpty(path))return null;
  var match=Regex.Match(path,@"^\$\.steps\[(\d+)\]\.arguments(.*)$");
  if(!match.Success||!int.TryParse(match.Groups[1].Value,out var stepIndex))return null;
  var contextJson=JsonSerializer.SerializeToElement(context,ContextJson);
  var stepKey=ContextText(contextJson,"stepKey");
  if(string.IsNullOrEmpty(stepKey))return null;
  var suffix=match.Groups[2].Value;
  var pointer=OperationPointer(suffix);
  if(contextJson.TryGetProperty("details",out var details)&&details.ValueKind==JsonValueKind.Object&&
     details.TryGetProperty("unknownFields",out var unknown)&&unknown.GetArrayLength()>0&&unknown[0].GetString() is string field&&suffix.EndsWith("."+field,StringComparison.Ordinal)){
   pointer=OperationPointer(suffix[..^(field.Length+1)])+"/"+EscapePointer(field);
   reason="该位置有未声明字段，可用 remove=true 移除。";
  }
  if(pointer is null)return null;
  var unvalidated=ContextArrayCount(contextJson,"unvalidatedSteps")??OperationUnvalidatedSteps(arguments,stepIndex);
  return new{turnId=turn,round,stepIndex,stepKey,tool=ContextText(contextJson,"tool"),path=pointer,unvalidatedSteps=unvalidated,reason=OperationReason(reason)};
 }
 static string? ContextText(JsonElement context,string name)
  =>context.ValueKind==JsonValueKind.Object&&context.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
 static int? ContextArrayCount(JsonElement context,string name)
  =>context.ValueKind==JsonValueKind.Object&&context.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.Array?value.GetArrayLength():null;
 static string? OperationReason(string? reason)=>string.IsNullOrWhiteSpace(reason)?null:ConversationText.Compact(reason.Trim(),160);
 static string? OperationRepairPath(object? context)
 {
  var json=JsonSerializer.SerializeToElement(context,ContextJson);
  if(json.ValueKind!=JsonValueKind.Object)return null;
  if(json.TryGetProperty("target",out var target)&&target.ValueKind==JsonValueKind.Object&&target.TryGetProperty("path",out var path)&&path.ValueKind==JsonValueKind.String)return path.GetString();
  return json.TryGetProperty("path",out var direct)&&direct.ValueKind==JsonValueKind.String?direct.GetString():null;
 }
 static int? OperationUnvalidatedSteps(string arguments,int stepIndex)
 {
  try{using var json=JsonDocument.Parse(arguments);if(json.RootElement.ValueKind!=JsonValueKind.Object||!json.RootElement.TryGetProperty("steps",out var steps)||steps.ValueKind!=JsonValueKind.Array||stepIndex>=steps.GetArrayLength())return null;return steps.GetArrayLength()-stepIndex-1;}
  catch(JsonException){return null;}
 }
 static string? OperationPointer(string suffix)
 {
  if(string.IsNullOrEmpty(suffix))return null;
  var builder=new System.Text.StringBuilder();
  foreach(Match part in Regex.Matches(suffix,@"\.([^\.\[\]]+)|\[(\d+)\]")){
   var segment=part.Groups[1].Success?part.Groups[1].Value:part.Groups[2].Value;
   builder.Append('/').Append(EscapePointer(segment));
  }
  return builder.Length==0?null:builder.ToString();
 }
 // Repair is a replay of the original group. Stored repairs may themselves point at an earlier
 // failed call, so the chain is resolved from the oldest full steps and every change is applied once.
 static async Task<JsonElement> ResolveOperationRepairAsync(IWorkspace db,Actor requester,AgentConversation conversation,Guid running,IReadOnlyList<Actor> audience,JsonElement args,CancellationToken token)
 {
  var root=await RepairedOperationRootAsync(db,requester,conversation,running,audience,args,new HashSet<(Guid Turn,int Round)>(),0,token);
  return JsonSerializer.SerializeToElement(root);
 }
 static async Task<JsonObject> RepairedOperationRootAsync(IWorkspace db,Actor requester,AgentConversation conversation,Guid running,IReadOnlyList<Actor> audience,JsonElement repair,HashSet<(Guid Turn,int Round)> seen,int depth,CancellationToken token)
 {
  token.ThrowIfCancellationRequested();
  if(depth>=8)throw new ToolArgumentsException("$.repairOf",expected:"最多连续局部修正 8 次",actual:"修正链过长",code:"repair_not_found");
  if(repair.ValueKind!=JsonValueKind.Object||!repair.TryGetProperty("repairOf",out var target)||target.ValueKind!=JsonValueKind.Object)
   throw new ToolArgumentsException("$.repairOf",expected:"失败回执中的 repairOf 对象",actual:"缺少定位信息",code:"repair_not_found");
  if(!target.TryGetProperty("turnId",out var turnValue)||!target.TryGetProperty("round",out var roundValue))
   throw new ToolArgumentsException("$.repairOf",expected:"失败回执中的 turnId 和 round",actual:"定位信息不完整",code:"repair_not_found");
  var turn=ReadReference(turnValue,"$.repairOf.turnId");var roundValueLength=ReadInteger(roundValue,"$.repairOf.round");
  if(roundValueLength is <1 or >int.MaxValue)throw new ToolArgumentsException("$.repairOf.round",expected:"失败回执中的正整数轮次",actual:roundValueLength.ToString(System.Globalization.CultureInfo.InvariantCulture),code:"repair_not_found");
  var round=(int)roundValueLength;
  if(!seen.Add((turn,round)))throw new ToolArgumentsException("$.repairOf",expected:"不同失败回执的修正链",actual:"修正链出现循环",code:"repair_not_found");
  // Running already checks the current turn for the audience. Older receipts follow the history reader.
  if(turn!=running){
   var source=await db.AgentTurnAsync(requester,conversation.Id,turn);
   if(source is null||(await AuthorizedHistory(db,requester,conversation,audience,[source])).Count==0)throw new ToolArgumentsException("$.repairOf.turnId",expected:"同一会话中当前仍可读取的失败回执",actual:"回执不属于当前会话或已不可读取",code:"repair_not_found");
  }
  var receipt=(await db.AgentToolResultsAsync(requester,turn,true,round)).SingleOrDefault(r=>r.Round==round&&r.Tool=="prepare_operations")
   ??throw new ToolArgumentsException("$.repairOf",expected:"prepare_operations 的失败回执",actual:"未找到对应回执",code:"repair_not_found");
  if(!FailureHasRepair(receipt.Result))throw new ToolArgumentsException("$.repairOf",expected:"带 repairOf 的失败回执",actual:"该回执不是可局部修正的失败",code:"repair_not_found");
  JsonObject root;
  try{root=JsonNode.Parse(receipt.Arguments) as JsonObject??throw new JsonException();}
  catch(JsonException){throw new ToolArgumentsException("$.repairOf",expected:"可还原的原组合参数",actual:"失败回执参数已损坏",code:"repair_not_found");}
  if(root["steps"] is not JsonArray){
   if(root["repairOf"] is null||root["changes"] is null)throw new ToolArgumentsException("$.repairOf",expected:"包含 steps 或上一份局部修正的参数",actual:"失败回执无法还原整组",code:"repair_not_found");
   root=await RepairedOperationRootAsync(db,requester,conversation,running,audience,JsonSerializer.SerializeToElement(root),seen,depth+1,token);
  }
  if(!repair.TryGetProperty("changes",out var changes)||root["steps"] is not JsonArray steps)
   throw new ToolArgumentsException("$.changes",expected:"与原组合对应的字段修改",actual:"缺少 changes 或原步骤",code:"repair_not_found");
  ApplyOperationChanges(steps,changes,"$.changes");
  return root;
 }
 static bool FailureHasRepair(string result)
 {
  try{using var json=JsonDocument.Parse(result);return json.RootElement.ValueKind==JsonValueKind.Object&&json.RootElement.TryGetProperty("repairOf",out var repair)&&repair.ValueKind==JsonValueKind.Object;}
  catch(JsonException){return false;}
 }
 static void ApplyOperationChanges(JsonArray steps,JsonElement changes,string path)
 {
  if(changes.ValueKind!=JsonValueKind.Array||changes.GetArrayLength() is <1 or >MaximumRepairChanges)
   throw new ToolArgumentsException(path,expected:$"1～{MaximumRepairChanges} 个字段修改",actual:"changes 数量无效");
  var index=0;
  foreach(var change in changes.EnumerateArray()){
   var at=$"{path}[{index++}]";
   if(change.ValueKind!=JsonValueKind.Object)throw ArgumentError(at,"包含 stepKey、path、value 的对象",change);
   var remove=change.TryGetProperty("remove",out var flag);
   CheckFields(change,at,["stepKey","path",remove?"remove":"value"],[]);
   if(remove&&flag.ValueKind!=JsonValueKind.True)throw new ToolArgumentsException(at+".remove",expected:"删除已有对象字段时传 true");
   var stepKey=ReadText(change.GetProperty("stepKey"),at+".stepKey");
   var pointer=ReadText(change.GetProperty("path"),at+".path");
   var matches=steps.OfType<JsonObject>().Where(s=>s["key"] is JsonValue key&&key.TryGetValue<string>(out var text)&&text==stepKey).ToArray();
   if(matches.Length!=1)throw new ToolArgumentsException(at+".stepKey",expected:"原组合中唯一的步骤 key",actual:stepKey);
   var step=matches[0];
   if(step["arguments"] is not JsonObject arguments)throw new ToolArgumentsException(at+".path",expected:"该步骤有对象形式的 arguments",actual:"arguments 不是对象");
   SetOperationPointer(arguments,pointer,remove?default:change.GetProperty("value"),at+".path");
  }
 }
 static void SetOperationPointer(JsonObject root,string pointer,JsonElement value,string path)
 {
  if(pointer.Length<2||pointer[0]!='/')throw new ToolArgumentsException(path,expected:"以 / 开头的字段路径，例如 /lines/2/skuCode",actual:pointer);
  var parts=pointer.Split('/').Skip(1).Select(UnescapePointer).ToArray();
  JsonNode? current=root;
  foreach(var part in parts.Take(parts.Length-1)){
   if(current is JsonObject obj){
    if(obj[part] is null&&value.ValueKind!=JsonValueKind.Undefined)obj[part]=new JsonObject();
    current=obj[part];
   }else if(current is JsonArray array){
    if(!int.TryParse(part,out var index)||index<0||index>=array.Count)throw new ToolArgumentsException(path,expected:"原步骤中存在的数组下标",actual:pointer);
    current=array[index];
   }else throw new ToolArgumentsException(path,expected:"原步骤中的对象或数组路径",actual:pointer);
  }
  var last=parts[^1];
  if(value.ValueKind==JsonValueKind.Undefined){
   if(current is not JsonObject parent||!parent.Remove(last))throw new ToolArgumentsException(path,expected:"原步骤中存在的对象字段",actual:pointer);
   return;
  }
  var node=ParseRepairValue(value);
  if(current is JsonObject target)target[last]=node;
  else if(current is JsonArray list){
   if(!int.TryParse(last,out var index)||index<0||index>=list.Count)throw new ToolArgumentsException(path,expected:"原步骤中存在的数组下标",actual:pointer);
   list[index]=node;
  }else throw new ToolArgumentsException(path,expected:"原步骤中的对象或数组路径",actual:pointer);
 }
 static JsonNode? ParseRepairValue(JsonElement value)=>JsonNode.Parse(value.GetRawText());
 static string EscapePointer(string segment)=>segment.Replace("~","~0").Replace("/","~1");
 static string UnescapePointer(string segment)=>segment.Replace("~1","/").Replace("~0","~");
}