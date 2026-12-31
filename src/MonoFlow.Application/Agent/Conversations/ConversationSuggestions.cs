using System.Text.Json;
namespace MonoFlow.Application;

public static class ConversationSuggestions
{
 public const string Marker="<!-- next-request:";
 internal const string Guidance="最终答复后，结合当前请求和实际结果，给出一条用户可能接着提出的简短问题或请求，以用户口吻表达，不代替用户作决定或补造信息；没有合适的下一步就省略。建议用用户当前语言，单行、不超过 100 字。正文结束后另起一行输出 <!-- next-request: [\"建议内容\"] -->，这是输入框建议元数据，不在正文重复，也不为生成建议单独调用工具。";
 public static IReadOnlyList<string> Parse(string json)
 {
  if(json.Length>4096)return [];
  try{
   using var document=JsonDocument.Parse(json);
   if(document.RootElement.ValueKind!=JsonValueKind.Array)return [];
   return document.RootElement.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String).Select(x=>x.GetString()!.Trim())
    .Where(s=>s.Length is >0 and <=100&&!s.Any(char.IsControl)).Take(1).ToArray();
  }catch(JsonException){return [];}
 }
 // The optional footer travels with the answer, without another model round. Hold a split marker
 // until it is recognizable so metadata never flashes in the streamed reply; bound malformed input.
 internal sealed class StreamFilter
 {
  string pending="",metadata="";bool overflow;
  public bool HasMetadata{get;private set;}
  public IReadOnlyList<string> Suggestions{get;private set;}=[];
  public string Append(string text)
  {
   if(HasMetadata){AddMetadata(text);return "";}
   pending+=text;var at=pending.IndexOf(Marker,StringComparison.Ordinal);
   if(at>=0){var visible=pending[..at];HasMetadata=true;AddMetadata(pending[(at+Marker.Length)..]);pending="";return visible;}
   var keep=Math.Min(pending.Length,Marker.Length-1);
   while(keep>0&&!pending.EndsWith(Marker[..keep],StringComparison.Ordinal))keep--;
   var result=pending[..(pending.Length-keep)];pending=pending[(pending.Length-keep)..];return result;
  }
  void AddMetadata(string text){if(overflow)return;if(metadata.Length+text.Length>4096){overflow=true;metadata="";}else metadata+=text;}
  public string Complete()
  {
   if(HasMetadata&&!overflow){var value=metadata.Trim();if(value.EndsWith("-->",StringComparison.Ordinal))Suggestions=Parse(value[..^3].Trim());}
   var text=pending;pending="";return text;
  }
 }
}
