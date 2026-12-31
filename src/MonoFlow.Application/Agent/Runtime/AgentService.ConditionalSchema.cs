using System.Text.Json;
using System.Text.Json.Nodes;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // Resolve the declared required/enum discriminator, shared by shape validation and unknown-input handling.
 static JsonElement EffectiveToolSchema(JsonElement schema,JsonElement value)
 {
  if(schema.ValueKind!=JsonValueKind.Object||!schema.TryGetProperty("if",out var condition))return schema;
  bool Matches(JsonElement rule,JsonElement input)
  {
   if(rule.TryGetProperty("enum",out var choices)&&!choices.EnumerateArray().Any(c=>JsonNode.DeepEquals(JsonNode.Parse(c.GetRawText()),JsonNode.Parse(input.GetRawText()))))return false;
   if(rule.TryGetProperty("required",out var required)&&(input.ValueKind!=JsonValueKind.Object||required.EnumerateArray().Any(n=>!input.TryGetProperty(n.GetString()!,out _))))return false;
   if(rule.TryGetProperty("properties",out var fields)&&input.ValueKind==JsonValueKind.Object)
    foreach(var field in fields.EnumerateObject())if(input.TryGetProperty(field.Name,out var child)&&!Matches(field.Value,child))return false;
   return true;
  }
  var node=JsonNode.Parse(schema.GetRawText())!.AsObject();var branch=Matches(condition,value)?"then":"else";
  var selected=node[branch]?.DeepClone() as JsonObject;node.Remove("if");node.Remove("then");node.Remove("else");
  if(selected is not null)foreach(var field in selected){
   if(field.Key=="properties"&&node["properties"] is JsonObject properties){foreach(var property in field.Value!.AsObject())properties[property.Key]=property.Value?.DeepClone();}
   else if(field.Key=="required"){
    var names=(node["required"]?.AsArray()??[]).Concat(field.Value!.AsArray()).Select(n=>n!.GetValue<string>()).Distinct();node["required"]=new JsonArray(names.Select(n=>(JsonNode?)JsonValue.Create(n)).ToArray());
   }else node[field.Key]=field.Value?.DeepClone();
  }
  return EffectiveToolSchema(JsonSerializer.SerializeToElement(node),value);
 }
}
