using System.Text.Json;
namespace MonoFlow.Application;
// Business decimals compare by value, independently of database scale or JSON property order.
public static class AgentPreviewValues
{
 public static bool Equal(JsonElement left,JsonElement right)
 {
  if(left.ValueKind!=right.ValueKind)return false;
  return left.ValueKind switch{
   JsonValueKind.Object=>left.EnumerateObject().Count()==right.EnumerateObject().Count()&&left.EnumerateObject().All(p=>right.TryGetProperty(p.Name,out var value)&&Equal(p.Value,value)),
   JsonValueKind.Array=>left.GetArrayLength()==right.GetArrayLength()&&left.EnumerateArray().Zip(right.EnumerateArray()).All(p=>Equal(p.First,p.Second)),
   JsonValueKind.Number=>left.TryGetDecimal(out var a)&&right.TryGetDecimal(out var b)?a==b:left.GetRawText()==right.GetRawText(),
   JsonValueKind.String=>left.GetString()==right.GetString(),
   _=>true
  };
 }
}
