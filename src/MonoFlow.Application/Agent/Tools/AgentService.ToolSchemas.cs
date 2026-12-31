using System.Collections.Concurrent;
using System.Text.Json;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // 仅缓存服务端工具定义，不缓存用户权限或业务数据。
 static class ToolDefinitionCache
 {
  public static readonly ConcurrentDictionary<string,JsonElement> Schemas=new(StringComparer.Ordinal);
  public static readonly ConcurrentDictionary<string,AgentTool> Tools=new(StringComparer.Ordinal);
 }
 static string BankFieldDescription(string field)=>field switch{
  "accountName"=>"银行账户名称，按开户资料填写。","bankName"=>"开户银行及支行全称，行号另填 bankCode。",
  "bankAccount"=>"银行账号，文本保存，保留前导零。","bankCode"=>"银行行号／分支清算代码，文本保存，保留前导零；与账号、SWIFT、IBAN 分开。",
  _=>throw new ArgumentOutOfRangeException(nameof(field))};
 static object BankToolField(string field)=>new{type="string",maxLength=field=="bankCode"?40:160,description=BankFieldDescription(field)};
 static object ReferenceToolField(string description)=>new{type="string",format="uuid",description};
 static object ProductIdField()=>ReferenceToolField("型号 UUID：search_products/list_products 的 items.id 或型号详情 product.id；search_sales_skus 使用 productId，其 id 属于 SKU。");
 static object SkuIdField()=>ReferenceToolField("当前型号下的 SKU UUID：search_sales_skus 的 id 或型号详情 specifications[].id，与型号 productId 对应。");
 static JsonElement ToolSchema(string json)
 {
  if(ToolDefinitionCache.Schemas.TryGetValue(json,out var cached))return cached;
  using var document=JsonDocument.Parse(json);var schema=document.RootElement.Clone();
  if(ToolDefinitionCache.Schemas.Count<512)return ToolDefinitionCache.Schemas.GetOrAdd(json,schema);return schema;
 }
 static AgentTool ModelToolDefinition(AgentTool tool,bool unknown)
 {
  var business=BusinessAgentCommands.Guidance(tool.Name);
  if(business is not null)tool=tool with{Description=business+"。"+tool.Description};
  var key=tool.Name+"/"+unknown+"/"+tool.Description+"/"+tool.Schema.GetRawText();
  if(ToolDefinitionCache.Tools.TryGetValue(key,out var cached))return cached;
  var result=ContactTool(WithProposalContract(ToolCapabilities(tool)));if(unknown)result=WithUnknownInputs(result);
  // 中文说明统一为实际字符，避免不同构造路径的 Unicode 转义膨胀目录和容量估算。
  result=result with{Schema=JsonSerializer.SerializeToElement(result.Schema,ContextJson)};
  if(ToolDefinitionCache.Tools.Count<512)return ToolDefinitionCache.Tools.GetOrAdd(key,result);return result;
 }
}
