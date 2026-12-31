using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// DashScope's extractor requires thinking even when the task never reads a page.
// Keep it available as an explicit, model-selected call instead of coupling every request to it.
public static class AgentWebTools
{
 public const string ReadPage="read_web_page";
 public static bool Enabled(ModelConnection c)=>c.WebEnabled&&c.ApiFormat==ModelApi.Responses&&NeedsSeparateReader(c)&&ModelApi.WebTools(c.ApiFormat,c.WebToolsJson).EnumerateArray().Any(t=>t.GetProperty("type").GetString()=="web_extractor");
 static bool NeedsSeparateReader(ModelConnection c)=>KnownHybrid(c)||IsDashScope(c)&&c.Model=="deepseek-v4.1-flash-1214"&&c.ReasoningEffort=="none";
 static bool IsDashScope(ModelConnection c)=>Uri.TryCreate(c.BaseUrl,UriKind.Absolute,out var uri)&&(uri.Host is "dashscope.aliyuncs.com" or "dashscope-intl.aliyuncs.com");
 public static bool KnownHybrid(ModelConnection c)=>IsDashScope(c)&&(c.Model=="qwen3.8-flash"||c.Model.StartsWith("qwen3.8-flash-",StringComparison.Ordinal)&&!c.Model.Contains("thinking",StringComparison.OrdinalIgnoreCase));
 public static readonly AgentTool Tool=new(ReadPage,"读取指定公开网页，不发起联网搜索。返回逐网址的 pages 和原始提取结果 extractions（通过 extractionIds 关联）；content 是模型整理文本。callStatus=completed 仅表示调用结束；contentStatus=unknown 表示供应商未明确内容是否可用，不能当作已核实。适合需要网页正文、条款或细节时使用；搜索由原生搜索工具提供。urls 填真实 HTTP/HTTPS 地址，purpose 只描述需要读取的内容，不包含业务或个人资料。只读，不操作业务。",JsonSerializer.SerializeToElement(new{type="object",additionalProperties=false,properties=new{urls=new{type="array",minItems=1,maxItems=3,items=new{type="string",maxLength=2000}},purpose=new{type="string",minLength=1,maxLength=1000}},required=new[]{"urls","purpose"}}));
 public static (string[] Urls,string Purpose) Arguments(string input)
 {
  try
  {
   using var document=JsonDocument.Parse(input,new(){MaxDepth=8});var args=document.RootElement;
   if(args.ValueKind!=JsonValueKind.Object||args.EnumerateObject().Any(p=>p.Name is not ("urls" or "purpose"))||!args.TryGetProperty("urls",out var list)||list.ValueKind!=JsonValueKind.Array||list.GetArrayLength() is <1 or >3||!args.TryGetProperty("purpose",out var purpose)||purpose.ValueKind!=JsonValueKind.String)throw new RuleViolation("网页读取须填写 1～3 个公开地址和读取目的。","parameters");
   var text=purpose.GetString()!.Trim();if(text.Length is <1 or >1000)throw new RuleViolation("网页读取目的须为 1～1000 字。","parameters");
   var urls=list.EnumerateArray().Select(v=>v.ValueKind==JsonValueKind.String?v.GetString()!:"").ToArray();
   foreach(var url in urls)if(url.Length>2000||url.Any(char.IsControl)||!Uri.TryCreate(url,UriKind.Absolute,out var uri)||uri.Scheme is not ("http" or "https")||uri.UserInfo.Length>0||uri.IsLoopback)throw new RuleViolation("网页读取只支持不含账号的公开 HTTP/HTTPS 地址。","parameters");
   return(urls,text);
  }
  catch(JsonException){throw new RuleViolation("网页读取参数不是有效 JSON。","parameters");}
 }
}
