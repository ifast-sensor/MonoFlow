using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
namespace MonoFlow.Application;

// 完整回执保存在 agent_tool_results，这里只生成有大小限制的模型副本。
public static partial class AgentToolResultProjection
{
 public const int DefaultMaximum=12000;
 // 只过滤持久化和回放副本。并行调用按 ID 成对移除，保留同条消息里的正文和其他工具。
 internal static IEnumerable<ChatMessage> WithoutTransientTools(IReadOnlyList<ChatMessage> messages)
 {
  var ids=messages.SelectMany(m=>m.Contents).OfType<FunctionCallContent>()
   .Where(c=>AgentToolResult.TransientTools.Contains(c.Name)).Select(c=>c.CallId).ToHashSet();
  if(ids.Count==0)return messages;
  bool Keep(AIContent content)=>content switch{
   FunctionCallContent call=>!ids.Contains(call.CallId),
   FunctionResultContent result=>!ids.Contains(result.CallId),
   _=>true
  };
  return messages.Select(m=>{
   if(m.Contents.All(Keep))return m;
   var copy=m.Clone();copy.Contents=m.Contents.Where(Keep).ToList();return copy;
  }).Where(m=>m.Contents.Count>0);
 }
 // 只修改已落库、带回读位置的模型副本，调用和结果保持成对。
 internal static IReadOnlyList<ChatMessage> Tighten(IReadOnlyList<ChatMessage> messages,bool keepLatest=true)
 {
  var results=messages.SelectMany((m,i)=>m.Contents.Select((c,j)=>(Message:i,Content:j,Result:c as FunctionResultContent))).Where(x=>x.Result is not null).ToArray();
  var last=results.LastOrDefault().Result;
  // 最近一条保留完整，供模型基于刚取得的结果继续决策；仍超目标时再统一缩减。
  (int Message,int Content)? keep=keepLatest&&last is not null&&IsReducible(last)?(results[^1].Message,results[^1].Content):null;
  ChatMessage[]? copy=null;
  for(var i=0;i<messages.Count;i++){
   List<AIContent>? contents=null;var message=messages[i];
   for(var j=0;j<message.Contents.Count;j++)if(message.Contents[j] is FunctionResultContent result&&!(keep is {} recent&&recent.Message==i&&recent.Content==j)&&IsReducible(result)){
    var text=Text(result)!;var reduced=Reduce(text,null,null,3000);if(reduced==text)continue;
    contents??=message.Contents.ToList();contents[j]=new FunctionResultContent(result.CallId,reduced);
   }
   if(contents is null)continue;
   copy??=messages.ToArray();copy[i]=message.Clone();copy[i].Contents=contents;
  }
  return copy??messages;
 }
 // Failed operation calls can carry tens of kilobytes of unchanged steps. Once a repair receipt
 // exists the model only needs the repair position and step identities; keep the call/result pair
 // valid and keep child tool names so tool retention still sees them.
 public static IReadOnlyList<ChatMessage> TightenFailedOperations(IReadOnlyList<ChatMessage> messages)
 {
  var failures=new HashSet<string>(StringComparer.Ordinal);
  foreach(var result in messages.SelectMany(m=>m.Contents).OfType<FunctionResultContent>()){
   var text=Text(result);if(text is null||!text.Contains("\"repairOf\"",StringComparison.Ordinal))continue;
   try{if(JsonNode.Parse(text) is JsonObject root&&root["repairOf"] is JsonObject)failures.Add(result.CallId);}catch(JsonException){}
  }
  if(failures.Count==0)return messages;
  ChatMessage[]? copy=null;
  for(var i=0;i<messages.Count;i++){
   List<AIContent>? contents=null;
   for(var j=0;j<messages[i].Contents.Count;j++)if(messages[i].Contents[j] is FunctionCallContent call&&call.Name=="prepare_operations"&&failures.Contains(call.CallId)&&CompactCall(call) is {} compact){
    contents??=messages[i].Contents.ToList();contents[j]=compact;
   }
   if(contents is null)continue;
   copy??=messages.ToArray();copy[i]=messages[i].Clone();copy[i].Contents=contents;
  }
  return copy??messages;
 }
 static FunctionCallContent? CompactCall(FunctionCallContent call)
 {
  try{
   var args=JsonSerializer.SerializeToNode(call.Arguments,Json) as JsonObject;
   if(args is null||args["contextOmitted"]?.GetValue<bool>()==true)return null;
   var compact=new JsonObject{["contextOmitted"]=true};
   if(args["steps"] is JsonArray steps){
    compact["stepCount"]=steps.Count;
    compact["steps"]=Positions(steps,"key","tool");
    if(args["tool"] is {} common)compact["tool"]=common.DeepClone();
   }else if(args["changes"] is JsonArray changes){
    compact["changes"]=Positions(changes,"stepKey","path");
   }else return null;
   compact["omitted"]="完整参数已省略，可使用失败回执中的 repairOf 继续修正。";
   return new FunctionCallContent(call.CallId,call.Name,JsonSerializer.Deserialize<Dictionary<string,object?>>(compact.ToJsonString(Json),Json));
  }catch(JsonException){return null;}
 }
 static JsonArray Positions(JsonArray entries,string first,string second)
 {
  var positions=new JsonArray();
  foreach(var entry in entries.OfType<JsonObject>()){
   var item=new JsonObject();
   if(entry[first] is {} a)item[first]=a.DeepClone();
   if(entry[second] is {} b)item[second]=b.DeepClone();
   positions.Add(item);
  }
  return positions;
 }
 static string? Text(FunctionResultContent result)=>result.Result is string s?s:result.Result is JsonElement e&&e.ValueKind==JsonValueKind.String?e.GetString():null;
 static bool IsReducible(FunctionResultContent result)=>Text(result) is {} text&&text.Length>3000&&text.Contains("\"readback\"",StringComparison.Ordinal);
 static readonly JsonSerializerOptions Json=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
 static readonly HashSet<string> Narrative=new(StringComparer.OrdinalIgnoreCase){"description","context","excerpt","snippet","content","text","body"};
 static readonly string[] FeedbackFields=["recovery","path","expected","actual","reason","errorsTruncated","repairOf"];
 static bool Identity(string name)=>name.EndsWith("id",StringComparison.OrdinalIgnoreCase)||name.EndsWith("version",StringComparison.OrdinalIgnoreCase)||name.EndsWith("hash",StringComparison.OrdinalIgnoreCase)||name is "status" or "state" or "businessSaved" or "code" or "number" or "expectedHash" or "proposalHash";
 // 优先缩短叙述，再省略整项；保留关键标识、执行状态和完整结果的回读地址。
 public static string Reduce(string result,Guid? turnId,int? round,int maximum=DefaultMaximum)
 {
  ArgumentOutOfRangeException.ThrowIfLessThan(maximum,512);
  if(result.Length<=maximum&&(turnId is null||result.Length<=3000))return result;
  JsonNode? parsed;try{parsed=JsonNode.Parse(result);}catch(JsonException){return result;}
  var root=parsed as JsonObject??new JsonObject{["result"]=parsed};
  // 多工具结果合并后可能还需压缩，较长回执提前附上回读地址。
  if(turnId.HasValue)root["readback"]=JsonSerializer.SerializeToNode(new{part="progress",turnId,round,instruction="使用 read_conversation_message 回读完整结果，round 为空时省略。省略项不代表不存在。"},Json);
  if(result.Length<=maximum&&root.ToJsonString(Json) is var full&&full.Length<=maximum)return full;
  // 提案不是查询候选：不能删掉后半组步骤后仍让模型以为已核对整组。
  if(root["status"] is JsonValue status&&status.TryGetValue<string>(out var statusText)&&statusText=="prepared")
   return ReduceProposal(root,root["preview"] as JsonObject??root,maximum);
  var originalItems=(root["items"] as JsonArray)?.Count;var originalErrors=(root["errors"] as JsonArray)?.Count;var shortened=false;
  var shortenedFields=root["shortenedFields"] as JsonObject??new JsonObject();var knownShortened=new HashSet<string>(shortenedFields.Select(p=>p.Key),StringComparer.Ordinal);
  void Shorten(JsonNode? node,string path)
  {
   if(node is JsonObject obj)foreach(var pair in obj.ToArray()){
    var child=path+"/"+pair.Key;
    if(Narrative.Contains(pair.Key)&&pair.Value is JsonValue v&&v.TryGetValue<string>(out var text)&&text.Length>160){
     var length=char.IsHighSurrogate(text[159])?159:160;obj[pair.Key]=text[..length]+"…";shortened=true;
     if(knownShortened.Add(child))shortenedFields[child]=JsonValue.Create(text.Length);
    }
    else Shorten(pair.Value,child);
   }
   else if(node is JsonArray array)for(var i=0;i<array.Count;i++)Shorten(array[i],path+"/"+i);
  }
  Shorten(root,"");
  root["fieldsShortened"]=shortened||root["fieldsShortened"]?.GetValue<bool>()==true;
  if(shortenedFields.Count>0)root["shortenedFields"]=shortenedFields;
  var omitted=root["omittedFields"] as JsonArray??new JsonArray();if(root["omittedFields"] is null)root["omittedFields"]=omitted;
  string Render(){if(originalItems.HasValue){root["originalItems"]??=originalItems.Value;root["returnedItems"]=(root["items"] as JsonArray)?.Count??0;}if(originalErrors.HasValue&&((root["errors"] as JsonArray)?.Count??0)<originalErrors.Value)root["errorsTruncated"]=true;return root.ToJsonString(Json);}
  root["resultTruncated"]=root["resultTruncated"]?.GetValue<bool>()==true;
  var compact=Render();
  // 整项省略并标明位置，避免截断 JSON 或改写保留字段的值。
  while(compact.Length>maximum)
  {
   var candidates=new List<(int Size,Action Remove)>();
   void Visit(JsonNode? node,string path)
   {
    if(node is JsonArray array&&array.Count>1){var count=Math.Max(1,array.Count/2);candidates.Add((array.Skip(array.Count-count).Sum(v=>v?.ToJsonString(Json).Length??4),()=>{for(var i=0;i<count;i++)array.RemoveAt(array.Count-1);if(!omitted.Any(v=>v?.GetValue<string>()==path+"[]"))omitted.Add(path+"[]");}));}
    if(node is JsonObject obj)foreach(var pair in obj.ToArray()){
     if(ReferenceEquals(obj,root)&&pair.Key is "readback" or "omittedFields" or "fieldsShortened" or "shortenedFields" or "resultTruncated" or "originalItems" or "returnedItems")continue;
     // 保留有界的纠错位置与恢复条件，避免压缩后只剩错误码而再次盲试。
     if(ReferenceEquals(obj,root)&&FeedbackFields.Contains(pair.Key)&&pair.Value?.ToJsonString(Json).Length<=512)continue;
     var child=path+"/"+pair.Key;
     if(pair.Value is JsonArray {Count:<=1}||pair.Value is JsonValue value&&value.TryGetValue<string>(out _)&&!Identity(pair.Key))candidates.Add((pair.Value.ToJsonString(Json).Length,()=>{obj.Remove(pair.Key);omitted.Add(child);}));
     Visit(pair.Value,child);
    }
    else if(node is JsonArray entries)for(var i=0;i<entries.Count;i++)Visit(entries[i],path+"/"+i);
   }
   Visit(root,"");
   var largest=candidates.OrderByDescending(c=>c.Size).FirstOrDefault();
   if(largest.Remove is null)break;
   largest.Remove();root["resultTruncated"]=true;compact=Render();
  }
  if(compact.Length<=maximum)return compact;
  // 极端嵌套结果仍超长时，只保留可容纳的标识和状态，详情由完整回执回读。
  var envelope=new JsonObject{["resultTruncated"]=true,["fieldsShortened"]=true,["readback"]=root["readback"]?.DeepClone(),["omittedFields"]=new JsonArray("details")};
  if(originalErrors>0){root["errorsTruncated"]=true;envelope["errorsTruncated"]=true;}
  if(root["shortenedFields"] is JsonObject fields){envelope["shortenedFields"]=fields.DeepClone();if(envelope.ToJsonString(Json).Length>maximum)envelope.Remove("shortenedFields");}
  foreach(var pair in root.Where(p=>Identity(p.Key)))if(pair.Value is JsonValue){envelope[pair.Key]=pair.Value.DeepClone();if(envelope.ToJsonString(Json).Length>maximum)envelope.Remove(pair.Key);}
  foreach(var name in FeedbackFields)if(root[name] is {} value&&value.ToJsonString(Json).Length<=512){envelope[name]=value.DeepClone();if(envelope.ToJsonString(Json).Length>maximum)envelope.Remove(name);}
  return envelope.ToJsonString(Json);
 }
 // 重新加载历史时沿用同一缩减规则，并关联原工具轮次，方便精确回读。
 public static void ReduceHistory(IReadOnlyList<ChatMessage> messages,Guid turn,IReadOnlyList<AgentToolResult> receipts)
 {
  foreach(var result in messages.SelectMany(m=>m.Contents).OfType<FunctionResultContent>()){
   var text=Text(result);
   if(text is null||text.Length<=DefaultMaximum)continue;
   var receipt=receipts.FirstOrDefault(r=>r.Result==text);
   result.Result=Reduce(text,turn,receipt?.Round);
  }
 }
}
