using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // 仅控制已授权查询的返回粒度。省略时保持原有字段和引用契约。
 static AgentTool WithSearchView(AgentTool tool,string summary,bool paged=false)
 {
  var schema=System.Text.Json.Nodes.JsonNode.Parse(tool.Schema.GetRawText())!;
  var fields=schema["properties"]!;
  if(paged)fields["page"]=JsonSerializer.SerializeToNode(new{type="integer",minimum=1,maximum=1000000,description="默认 1"});
  fields["view"]=JsonSerializer.SerializeToNode(new{type="string",@enum=new[]{"count","summary","detail"},description=$"只统计用 count；summary 返回{summary}；detail 默认，含完整候选信息。"});
  return tool with{Schema=JsonSerializer.SerializeToElement(schema)};
 }
 static SearchView ReadSearchView(JsonElement args,bool hideTotal)=>OptionalText(args,"view") switch
 {
  null or "detail"=>SearchView.Detail,
  "summary"=>SearchView.Summary,
  "count"=>hideTotal?SearchView.Summary:SearchView.Count,
  _=>throw new ToolArgumentsException("$.view",expected:"count、summary 或 detail")
 };
}
