using System.Text.Json;
using System.Text.RegularExpressions;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // Reuse each tool's schema before any rollback-only business preview. References are
 // checked for shape/order here; their actual values are validated after resolution.
 static void CheckOperationArguments(JsonElement steps,IReadOnlyList<AgentTool> available,string? defaultTool,IEnumerable<string>? priorKeys)
 {
  var keys=new HashSet<string>(priorKeys??[],StringComparer.Ordinal);
  var errors=new List<ToolArgumentIssue>();var truncated=false;var index=0;
  foreach(var item in steps.EnumerateArray())
  {
   var path=$"$.steps[{index++}]";string? key=null;string? tool=null;
   try
   {
    CheckFields(item,path,["key","arguments"],["tool","dependsOn"]);
    key=ReadText(item.GetProperty("key"),path+".key");
    if(!Regex.IsMatch(key,"^[a-zA-Z][a-zA-Z0-9_]{0,29}$")||keys.Contains(key))throw new ToolArgumentsException(path+".key",expected:"不重复的字母开头短标识",actual:key);
    tool=item.TryGetProperty("tool",out var name)?ReadText(name,path+".tool"):defaultTool;
    if(tool is null)throw new ToolArgumentsException(path+".tool",["tool"],expected:"填写步骤 tool，或在顶层指定公共 tool");
    var definition=available.SingleOrDefault(t=>t.Name==tool);
    if(definition is null||definition.Effect!=AgentToolEffect.Prepare||definition.Batchable)throw new RuleViolation("组合操作使用了未授权的准备工具。","operation_not_authorized");
    if(item.TryGetProperty("dependsOn",out var dependencies))
    {
     if(dependencies.ValueKind!=JsonValueKind.Array)throw ArgumentError(path+".dependsOn","字符串数组；无额外依赖时省略或使用 []",dependencies);
     var names=dependencies.EnumerateArray().Select((v,i)=>ReadText(v,$"{path}.dependsOn[{i}]")).ToArray();
     if(names.Any(n=>!keys.Contains(n))||names.Distinct().Count()!=names.Length)throw new ToolArgumentsException(path+".dependsOn",expected:"已声明前项，不重复、不循环",actual:"依赖不存在或重复");
    }
    bool Defer(JsonElement value,string at)
    {
     if(value.ValueKind!=JsonValueKind.Object||!value.TryGetProperty("$ref",out var reference))return false;
     if(at==path+".arguments"||value.EnumerateObject().Count()!=1||reference.ValueKind!=JsonValueKind.String)
      throw ArgumentError(at,"字段引用只使用对象 {\"$ref\":\"前项key.字段\"}",value);
     var parts=reference.GetString()!.Split('.');
     if(parts.Length<2||parts.Any(string.IsNullOrWhiteSpace)||!keys.Contains(parts[0]))throw ArgumentError(at,"已声明前项的结果字段；不能引用自己或未来步骤",value);
     return true;
    }
    CheckToolFieldsCore(definition.Schema,ValidationInput(tool,item.GetProperty("arguments")),path+".arguments",Defer);
   }
   catch(ToolArgumentsException ex)
   {
    var issues=ex.Errors.Count>0?ex.Errors:[new ToolArgumentIssue(ex.Path,ex.Missing,ex.Expected,ex.Actual,ex.Context)];
    foreach(var issue in issues)
    {
     if(errors.Count==20){truncated=true;break;}
     errors.Add(issue with{Context=new{stepKey=key,tool,details=issue.Context}});
    }
    truncated|=ex.ErrorsTruncated;
   }
   // Even a structurally invalid step may be repaired; do not produce spurious
   // forward-reference errors in later steps that already refer to its valid key.
   if(key is not null&&Regex.IsMatch(key,"^[a-zA-Z][a-zA-Z0-9_]{0,29}$"))keys.Add(key);
  }
  if(errors.Count>0){var first=errors[0];throw new ToolArgumentsException(first.Path,first.MissingRequiredFields,first.Expected,first.Actual,context:first.Context,errors:errors,errorsTruncated:truncated);}
 }
}
