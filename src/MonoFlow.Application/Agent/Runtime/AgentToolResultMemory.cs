using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
namespace MonoFlow.Application;

// 回执原文在 agent_tool_results；这里只提取跨轮仍需要的回读位置和读取状态。
public sealed record AgentToolReadback(string Tool,Guid TurnId,int Round,bool Compressed,string? FileId,string? FileName);
internal sealed record AgentDocumentRead(Guid FileId,string FileName,Guid TurnId,int Round,DateTime ObservedAt,string? Status,int? TotalPages,string? ReadPages,int[] ReadPageNumbers,int[] UnreadPages,int[] ReviewPages,int[] FailedPages,bool? HasMoreSections,int? NextOffset,bool? IsComplete);

internal static class AgentToolResultMemory
{
 internal static IReadOnlyList<AgentToolReadback> Readbacks(IReadOnlyList<ChatMessage> messages)
 {
  var names=messages.SelectMany(m=>m.Contents).OfType<FunctionCallContent>().GroupBy(c=>c.CallId,StringComparer.Ordinal).ToDictionary(g=>g.Key,g=>g.First().Name,StringComparer.Ordinal);
  var seen=new HashSet<(Guid TurnId,int Round)>();var result=new List<AgentToolReadback>();
  foreach(var content in messages.SelectMany(m=>m.Contents).OfType<FunctionResultContent>()){
   var text=Text(content);if(text is null||!text.Contains("\"readback\"",StringComparison.Ordinal))continue;
   var root=Parse(text);if(root?["readback"] is not JsonObject readback)continue;
   if(GuidValue(readback["turnId"]) is not Guid turn||IntValue(readback["round"]) is not int round||!seen.Add((turn,round)))continue;
   var source=root["source"] as JsonObject;
   result.Add(new(names.TryGetValue(content.CallId,out var name)?name:"tool",turn,round,Compressed(root),GuidValue(source?["id"])?.ToString(),StringValue(source?["name"])));
  }
  return result;
 }
 // 保持首次出现的位置，后来的同轮次信息覆盖旧值；会话检查点里的旧条目先放，当前历史在后。
 internal static IReadOnlyList<AgentToolReadback> Merge(params IEnumerable<AgentToolReadback>?[] groups)
 {
  var list=new List<AgentToolReadback>();var positions=new Dictionary<(Guid TurnId,int Round),int>();
  foreach(var item in groups.Where(g=>g is not null).SelectMany(g=>g!)){
   var key=(item.TurnId,item.Round);if(positions.TryGetValue(key,out var at))list[at]=item;else{positions[key]=list.Count;list.Add(item);}
  }
  return list;
 }
 internal static IReadOnlyDictionary<Guid,AgentDocumentRead> DocumentReads(IReadOnlyList<AgentToolResult>? receipts)
 {
  var reads=new Dictionary<Guid,AgentDocumentRead>();
  foreach(var receipt in receipts??[]){
   if(receipt.Tool!="read_conversation_file")continue;
   var root=Parse(receipt.Result);if(StringValue(root?["status"])=="available"&&root?["fileSource"] is JsonObject)continue;
   var source=root?["source"] as JsonObject;if(GuidValue(source?["id"]) is not Guid id)continue;
   reads[id]=new(id,StringValue(source?["name"])??"",receipt.TurnId,receipt.Round,receipt.ObservedAt,StringValue(root?["status"]),IntValue(root?["totalPages"]),StringValue(root?["readPages"]),Ints(root?["readPageNumbers"]),Ints(root?["unreadPages"]),Ints(root?["reviewPages"]),Ints(root?["failedPages"]),BoolValue(root?["hasMoreSections"]),IntValue(root?["nextOffset"]),BoolValue(root?["isComplete"]));
  }
  return reads;
 }
 static string? Text(FunctionResultContent result)=>result.Result switch{string text=>text,JsonElement element when element.ValueKind==JsonValueKind.String=>element.GetString(),_=>null};
 static JsonObject? Parse(string? text)
 {
  if(string.IsNullOrEmpty(text))return null;
  try{return JsonNode.Parse(text) as JsonObject;}catch(JsonException){return null;}
 }
 static bool Compressed(JsonObject root)=>BoolValue(root["fieldsShortened"])==true||BoolValue(root["resultTruncated"])==true||BoolValue(root["errorsTruncated"])==true||root["omittedFields"] is JsonArray{Count:>0};
 static Guid? GuidValue(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<Guid>(out var result)?result:null;
 static int? IntValue(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<int>(out var result)?result:null;
 static bool? BoolValue(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<bool>(out var result)?result:null;
 static string? StringValue(JsonNode? node)=>node is JsonValue value&&value.TryGetValue<string>(out var result)?result:null;
 static int[] Ints(JsonNode? node)=>node is JsonArray array?array.Select(item=>IntValue(item)).Where(value=>value.HasValue).Select(value=>value!.Value).ToArray():[];
}
