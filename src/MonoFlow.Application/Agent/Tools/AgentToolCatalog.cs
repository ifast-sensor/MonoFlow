using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// 共享工具元数据和语义向量；权限及可执行工具始终按本次会话确定。
public sealed class AgentToolCatalog(IKnowledgeEmbedding? embedding=null)
{
 static readonly Lazy<IReadOnlyList<AgentTool>> Index=new(AgentService.ToolSearchIndex);
 readonly ConcurrentDictionary<string,float[]> vectors=new(StringComparer.Ordinal);
 readonly SemaphoreSlim warming=new(1,1);
 DateTime retryAfter;
 public static readonly IReadOnlyDictionary<string,string> Groups=new Dictionary<string,string>
 {
  ["customer"]="客户资料、联系人、沟通记录与回访跟进",
  ["product"]="产品型号、SKU、规格参数、价格、品牌、分类与别名",
  ["sales"]="报价、订单、合同、收款、开票、签约主体与单据状态",
  ["delivery"]="发货、收货交期、设备租借归还与服务完成",
  ["knowledge"]="知识资料检索、版本、适用范围、校对与访问权限",
  ["document"]="附件、Excel 和 Word 检查与编辑、PDF 检查修改与选页、文件输出、打印模板、样张与成果文件",
  ["web"]="公开网页读取与互联网资料",
  ["collaboration"]="同事、协作共享、交接、待办、评论与收件箱",
  ["conversation"]="个人记忆、企业共享约定、跨会话回忆、会话文件、附件页面、历史消息与使用帮助",
  ["automation"]="自动化任务与执行计划",
  ["system"]="系统状态、存储占用与数据备份",
  ["proposal"]="组合业务操作、修订、提交与放弃提案"
 };
 public static string Group(string name)
 {
  if(name.Contains("automation",StringComparison.Ordinal))return "automation";
  if(name.Contains("customer",StringComparison.Ordinal))return "customer";
  if(name.Contains("knowledge",StringComparison.Ordinal))return "knowledge";
  if(name==AgentWebTools.ReadPage)return "web";
  if(name is "prepare_file_rename" or "optimize_image")return "document";
  if(name.Contains("pdf",StringComparison.Ordinal)||name is "inspect_word" or "edit_word" or "inspect_excel" or "edit_excel")return "document";
  if(name.Contains("template",StringComparison.Ordinal)||name.Contains("artifact",StringComparison.Ordinal)||name.Contains("attachment",StringComparison.Ordinal)||name.Contains("output",StringComparison.Ordinal))return "document";
  if(name.Contains("product_document",StringComparison.Ordinal))return "knowledge";
  if(name.Contains("product",StringComparison.Ordinal)||name.Contains("sku",StringComparison.Ordinal)||name=="prepare_parameter_definition")return "product";
  if(name.Contains("delivery",StringComparison.Ordinal)||name.Contains("shipment",StringComparison.Ordinal)||name.Contains("loan",StringComparison.Ordinal)||name.Contains("service_",StringComparison.Ordinal))return "delivery";
  if(name.Contains("collaboration",StringComparison.Ordinal)||name.Contains("work_item",StringComparison.Ordinal)||name.Contains("comment",StringComparison.Ordinal)||name is "search_people" or "prepare_sharing" or "list_inbox")return "collaboration";
  if(name.EndsWith("_memory",StringComparison.Ordinal)||name.Contains("conversation",StringComparison.Ordinal)||name is "usage_help" or "skip_group_reply")return "conversation";
  if(name is "get_system_status" or "get_storage_usage" or "get_backup_status")return "system";
  if(name is "prepare_operations" or "commit_proposal" or "discard_proposal")return "proposal";
  return "sales";
 }
 internal const int ProtectedToolLimit=3;
 internal const int RetainedToolLimit=10;
 // 常驻工具同时决定每次请求的工具数组前缀；顺序固定，缓存才不会被成员顺序打乱。
 internal static readonly string[] AlwaysNames=["search_tools","usage_help","commit_proposal","discard_proposal","prepare_operations","set_conversation_presentation","skip_group_reply","read_conversation_message"];
 // read_conversation_message 是工具回执的通用回读入口，必须随每次请求常驻，否则 readback 无法兑现。
 public static bool AlwaysAvailable(string name)=>Array.IndexOf(AlwaysNames,name)>=0;
 // 沿用已授权历史中的调用和加载回执；只浏览目录不代表加载过工具。
 internal static IEnumerable<string> RecentToolNames(IEnumerable<AgentToolResult> receipts)=>receipts.SelectMany(r=>r.Tool=="search_tools"?Enumerable.Reverse(LoadedToolNames(r.Result)):InvocationToolNames(r.Tool,r.Arguments));
 internal static IReadOnlyList<string> InvocationToolNames(string tool,string arguments)
 {
  if(tool!="prepare_operations")return [tool];
  try
  {
   using var json=JsonDocument.Parse(arguments);var root=json.RootElement;
   string? Name(JsonElement value)=>value.ValueKind==JsonValueKind.Object&&value.TryGetProperty("tool",out var name)&&name.ValueKind==JsonValueKind.String?name.GetString():null;
   var common=Name(root);
   return root.ValueKind==JsonValueKind.Object&&root.TryGetProperty("steps",out var steps)&&steps.ValueKind==JsonValueKind.Array
    ?steps.EnumerateArray().Select(s=>Name(s)??common).Where(n=>!string.IsNullOrWhiteSpace(n)).Select(n=>n!).Prepend(tool).Distinct(StringComparer.Ordinal).ToArray():[tool];
  }
  catch(JsonException){return [tool];}
 }
 internal static string[] LoadedToolNames(string result)
 {
  try{
   using var json=JsonDocument.Parse(result);var root=json.RootElement;
   if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("loaded",out var loaded)||loaded.ValueKind!=JsonValueKind.True)return [];
   return new[]{"items","relatedTools"}.SelectMany(field=>root.TryGetProperty(field,out var items)&&items.ValueKind==JsonValueKind.Array?items.EnumerateArray().ToArray():[])
    .Where(item=>item.ValueKind==JsonValueKind.Object&&item.TryGetProperty("name",out var name)&&name.ValueKind==JsonValueKind.String)
    .Select(item=>item.GetProperty("name").GetString()!).Distinct(StringComparer.Ordinal).ToArray();
  }catch(JsonException){return [];}
 }
 // 预载只提供定义，不执行工具。完整的授权目录始终可通过 search_tools 访问。
 static readonly string[] CommonReads=["search_customers","search_products","get_product","search_orders","search_shipments"];
 public static IReadOnlyList<AgentTool> InitialTools(IEnumerable<AgentTool> tools,IEnumerable<string> recent,int tokenBudget,Func<IReadOnlyList<AgentTool>,int> countTokens,bool hasFiles=false)
 {
  var catalog=tools.DistinctBy(t=>t.Name).ToDictionary(t=>t.Name,StringComparer.Ordinal);var names=new HashSet<string>(StringComparer.Ordinal);
  var history=recent.Reverse().Where(n=>!AlwaysAvailable(n)&&catalog.ContainsKey(n)).Distinct(StringComparer.Ordinal).ToArray();
  string[] files=hasFiles?["read_conversation_file","inspect_conversation_page"]:[];
  var reads=CommonReads.Where(n=>catalog.GetValueOrDefault(n)?.Effect==AgentToolEffect.Read);
  var priority=files.Concat(history.Take(ProtectedToolLimit)).Concat(reads).Concat(history.Skip(ProtectedToolLimit));
  foreach(var name in priority.Distinct(StringComparer.Ordinal)){
   if(names.Count>=RetainedToolLimit)break;
   if(!catalog.TryGetValue(name,out var tool))continue;
   var cost=countTokens([tool]);if(cost>tokenBudget)continue;
   names.Add(name);tokenBudget-=cost;
  }
  return AlwaysNames.Select(n=>catalog.GetValueOrDefault(n)).OfType<AgentTool>()
   .Concat(names.Order(StringComparer.Ordinal).Select(n=>catalog[n])).ToArray();
 }
 public static string Summary(AgentTool tool)
 {
  var end=tool.Description.IndexOf('。');
  return tool.Description[..Math.Min(end<0?tool.Description.Length:end,180)];
 }
 // 只列本次授权的名称，固定顺序方便复用前缀。小窗口保留分组，仍能按任务搜索。
 public static string Capabilities(IEnumerable<AgentTool> tools,int nameBudget=int.MaxValue,IReadOnlySet<string>? loaded=null)
 {
  var names=tools.Select(t=>t.Name).Where(n=>!AlwaysAvailable(n)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
  var showNames=names.Where(n=>loaded?.Contains(n)!=true).Sum(n=>n.Length+1)<=nameBudget;
  return string.Join("\n",names.GroupBy(Group).OrderBy(g=>g.Key,StringComparer.Ordinal)
   .Select(g=>{
    var deferred=showNames?string.Join(" ",g.Where(n=>loaded?.Contains(n)!=true)):"";
    return $"{g.Key}：{Groups[g.Key]}"+(deferred.Length>0?" | "+deferred:"");
   }));
 }
 static string Text(AgentTool tool)=>$"{tool.Name}\n{Groups[Group(tool.Name)]}\n{Summary(tool)}";
 string Key(AgentTool tool)=>embedding!.Profile.Id+"\n"+Text(tool);

 // 复用现有向量后台任务预热目录，模型请求不等待全目录计算。
 public Task WarmAsync(CancellationToken token=default)=>WarmAsync(Index.Value,token);
 public async Task WarmAsync(IEnumerable<AgentTool> tools,CancellationToken token=default)
 {
  if(embedding is null||DateTime.UtcNow<retryAfter||!await warming.WaitAsync(0,token))return;
  try{
   foreach(var tool in tools.Where(t=>!AlwaysAvailable(t.Name))){
    token.ThrowIfCancellationRequested();var key=Key(tool);if(vectors.ContainsKey(key))continue;
    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(25));
    var vector=await KnowledgeVectors.GenerateAsync(embedding,Text(tool),false,timeout.Token);KnowledgeVectors.Validate(vector);vectors[key]=vector;
   }
  }
  catch(OperationCanceledException)when(token.IsCancellationRequested){throw;}
  catch(Exception){retryAfter=DateTime.UtcNow.AddMinutes(1);}
  finally{warming.Release();}
 }
 // 只搜索已授权目录，精确名称优先；向量未就绪时仍可按关键词或分组查找。
 public async Task<AgentToolMatches> SearchAsync(IReadOnlyList<AgentTool> available,string query,string group="",int offset=0,int limit=5,CancellationToken token=default)
 {
  token.ThrowIfCancellationRequested();
  if(query.Length>300||offset<0||limit is <1 or >10)throw new RuleViolation("搜索词最多 300 字，offset 不小于 0，limit 为 1～10。","parameters");
  if(group.Length>0&&!Groups.ContainsKey(group))throw new RuleViolation("请使用能力目录中的分组名称。","parameters");
  var candidates=available.Where(t=>!AlwaysAvailable(t.Name)&&(group.Length==0||Group(t.Name)==group)).DistinctBy(t=>t.Name).OrderBy(t=>t.Name,StringComparer.Ordinal).ToArray();
  query=query.Trim();if(query.Length==0)return new(candidates.Skip(offset).Take(limit).ToArray(),"directory",candidates.Length,offset,limit);
  var names=query.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
  // 精确查询也识别常驻工具，避免把已可调用的提交入口报告为不存在。
  var exactCandidates=available.Where(t=>group.Length==0||Group(t.Name)==group).DistinctBy(t=>t.Name).ToArray();
  // 明确的工具名直接匹配；未授权、拼错或分组不符的名称不会借模糊搜索加载其他能力。
  if(names.All(n=>exactCandidates.Any(t=>t.Name.Equals(n,StringComparison.OrdinalIgnoreCase))||Regex.IsMatch(n,"^[a-z][a-z0-9]*(?:_[a-z0-9]+)+$",RegexOptions.IgnoreCase))){
   var exact=names.Select(n=>exactCandidates.FirstOrDefault(t=>t.Name.Equals(n,StringComparison.OrdinalIgnoreCase))).OfType<AgentTool>().ToArray();
   return new(exact.Skip(offset).Take(limit).ToArray(),"exact",exact.Length,offset,limit);
  }
  // 固定本次可用向量，避免后台预热在搜索中途改变排序。
  var ready=candidates.Select(t=>embedding is not null&&vectors.TryGetValue(Key(t),out var v)?v:null).ToArray();
  var semantic=ready.Any(v=>v is not null)?await KnowledgeVectors.TryQueryAsync(embedding,query,token):null;
  var terms=Terms(query);
  var ranked=candidates.Select((t,i)=>{
   var exact=names.Contains(t.Name,StringComparer.OrdinalIgnoreCase);
   var lexical=Match(t.Name+" "+Summary(t),terms)*0.8+Match(t.Description+" "+t.Schema.GetRawText(),terms)*0.2;
   var cosine=semantic is not null&&ready[i] is {} vector?vector.Zip(semantic.Vector,(a,b)=>(double)a*b).Sum():0;
   return (Tool:t,Score:exact?100:lexical*0.35+Math.Max(0,cosine)*0.65);
  }).Where(t=>t.Score>0).OrderByDescending(t=>t.Score).ThenBy(t=>t.Tool.Name,StringComparer.Ordinal).ToArray();
  var mode=semantic is null?"keyword_only":ready.All(v=>v is not null)?"hybrid":"hybrid_partial";
  return new(ranked.Skip(offset).Take(limit).Select(t=>t.Tool).ToArray(),mode,ranked.Length,offset,limit);
 }
 static string[] Terms(string text)
 {
  var terms=new HashSet<string>(StringComparer.Ordinal);
  foreach(Match match in Regex.Matches(text.ToLowerInvariant(),"[a-z0-9_]+|[\\p{IsCJKUnifiedIdeographs}]+")){
   var value=match.Value;terms.Add(value);
   if(value[0]>127&&value.Length>2)for(var i=0;i<value.Length-1;i++)terms.Add(value.Substring(i,2));
  }
  return terms.ToArray();
 }
 static double Match(string text,string[] terms)=>terms.Length==0?0:(double)terms.Count(t=>text.Contains(t,StringComparison.OrdinalIgnoreCase))/terms.Length;
}
public sealed record AgentToolMatches(IReadOnlyList<AgentTool> Tools,string Mode,int Total,int Offset,int Limit)
{
 public bool HasMore=>Offset+Tools.Count<Total;
}
