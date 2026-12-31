using System.Text.Json;
using Microsoft.Extensions.AI;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 static readonly AgentTool SearchToolsTool=new("search_tools","查找缺少的授权工具，支持自然语言或空格分隔的多个精确名称。省略 query 仅浏览目录；有 query 时匹配的定义自动加载到下一次请求，按实际 Schema 直接调用，无需等待或重复搜索。notLoaded 表示仍缺少的名称；hasMore 时可用 nextOffset 续载。",JsonSerializer.SerializeToElement(new{
  type="object",additionalProperties=false,properties=new{
   query=new{type="string",maxLength=300,description="例如：哪些客户该联系了；也可填写空格分隔的精确工具名。省略仅浏览目录。"},
   group=new{type="string",description="可选能力分组，使用能力目录中的英文标识；省略搜索所有可用分组。"},
   offset=new{type="integer",minimum=0,description="分页起点，默认 0。"},limit=new{type="integer",minimum=1,maximum=10,description="返回数量，默认 5。"}
  },required=Array.Empty<string>()}));

 // 搜索后把完整定义加入 MAF 的下一次请求，此处不执行业务操作。
 async Task<string> SearchToolsAsync(IReadOnlyList<AgentTool> available,IReadOnlyDictionary<string,AITool> functions,JsonElement args,CancellationToken token)
 {
  CheckOptional(args,[],"query","group","offset","limit");
  var query=(OptionalText(args,"query")??"").Trim();var group=(OptionalText(args,"group")??"").Trim();
  long Number(string key,long fallback)=>args.TryGetProperty(key,out var value)?ReadInteger(value,"$."+key):fallback;
  var offset=Number("offset",0);var limit=Number("limit",5);
  if(offset is <0 or >int.MaxValue)throw new ToolArgumentsException("$.offset",expected:"不小于 0 的整数",actual:offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
  if(limit is <1 or >10)throw new ToolArgumentsException("$.limit",expected:"1～10 的整数",actual:limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
  if(group.Length>0&&!AgentToolCatalog.Groups.ContainsKey(group))throw new ToolArgumentsException("$.group",expected:"能力目录中的英文分组标识",actual:group);
  var found=await toolSearch.SearchAsync(available,query,group,(int)offset,(int)limit,token);
  token.ThrowIfCancellationRequested();
  var options=FunctionInvokingChatClient.CurrentContext?.Options??throw new InvalidOperationException("Tool discovery requires an active MAF function invocation.");
  // 准备类工具同时加载组合入口，减少一轮搜索；组合入口不占搜索分页。
  var related=query.Length>0&&found.Tools.Any(t=>t.Effect==AgentToolEffect.Prepare&&!t.Batchable)&&!found.Tools.Any(t=>t.Name=="prepare_operations")
   ?available.Where(t=>t.Name=="prepare_operations").ToArray():Array.Empty<AgentTool>();
  string[] newlyLoaded=[],alreadyLoaded=[];
  if(query.Length>0){
   lock(options){
    // 加锁后替换列表，避免并行搜索互相覆盖或修改正在遍历的集合。
    var definitions=found.Tools.Concat(related).DistinctBy(t=>t.Name).ToArray();var loaded=(options.Tools??[]).Select(t=>t.Name).ToHashSet(StringComparer.Ordinal);
    newlyLoaded=definitions.Where(t=>!loaded.Contains(t.Name)).Select(t=>t.Name).ToArray();alreadyLoaded=definitions.Where(t=>loaded.Contains(t.Name)).Select(t=>t.Name).ToArray();
    options.Tools=(options.Tools??[]).Concat(newlyLoaded.Select(name=>functions[name])).ToList();
   }
  }
  var requested=found.Mode=="exact"?query.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray():[];
  var loadedNames=(options.Tools??[]).Select(t=>t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
  var notLoaded=requested.Where(n=>!loadedNames.Contains(n)).ToArray();
  return JsonSerializer.Serialize(new{mode=found.Mode,loaded=query.Length>0&&found.Tools.Count>0,newlyLoaded,alreadyLoaded,notLoaded,guidance=query.Length==0?null:notLoaded.Length>0?"仍有未加载名称；按精确工具名或 nextOffset 继续，不要改用相近词反复搜索。":found.Tools.Count==0?"未找到匹配工具；请核对名称或按能力目录搜索。":newlyLoaded.Length==0&&alreadyLoaded.Length>0?"这些工具已在当前请求中加载，直接按当前 Schema 调用；不要用相同或相近查询重复搜索。":"加载完成；搜索返回后的模型请求会自动带上完整定义，按实际 Schema 继续即可，无需等待用户回复、空调用或重复搜索。",total=found.Total,offset=found.Offset,hasMore=found.HasMore,nextOffset=found.HasMore?(int?)(found.Offset+found.Tools.Count):null,items=found.Tools.Select(t=>new{name=t.Name,group=AgentToolCatalog.Group(t.Name),summary=AgentToolCatalog.Summary(t)}),relatedTools=related.Select(t=>new{name=t.Name,summary=AgentToolCatalog.Summary(t)})},ContextJson);
 }
}
