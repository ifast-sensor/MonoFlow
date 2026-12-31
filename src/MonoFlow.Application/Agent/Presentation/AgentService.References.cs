using System.Text.Json;
using Microsoft.Extensions.AI;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // 报价和订单共用引用预检：一次反馈所有未命中行，不靠放宽标识校验纠错。
 static void CheckCommercialReferences(JsonElement args,AgentTurnReferences references)
 {
  var errors=new List<ToolArgumentIssue>();var truncated=false;
  void Check(JsonElement item,string field,string path,string type)
  {
   if(!item.TryGetProperty(field,out var value)||value.ValueKind!=JsonValueKind.String)return;
   var code=value.GetString()!;var exists=type switch{"customer"=>references.Customers.ContainsKey(code),"product"=>references.Products.ContainsKey(code),_=>references.Skus.ContainsKey(code)};
   if(exists)return;
   if(errors.Count==20){truncated=true;return;}
   var expected=type=="sku"?"该编码未在已授权查询的完整回执中登记为 SKU code，不代表目录里不存在；正文、摘要或历史回答里的编码不构成依据。应为完整查询回执返回的 SKU code，不是产品 code 或 UUID":type=="product"?"该编码未在已授权查询的完整回执中登记为产品 code，不代表目录里不存在；应为型号查询返回的产品 code，不是 SKU code":"该编码未在已授权查询的完整回执中登记，不代表客户不存在；应为客户查询返回的客户 code";
   var candidates=type switch{
    "customer"=>references.Customers.Take(10).Select(p=>(object)new{code=p.Key,id=p.Value}).ToArray(),
    "product"=>references.Products.Take(10).Select(p=>(object)new{code=p.Key,id=p.Value}).ToArray(),
    _=>references.Skus.Take(10).Select(p=>(object)new{code=p.Key,id=p.Value.Id,productId=p.Value.Product}).ToArray()};
   var total=type switch{"customer"=>references.Customers.Count,"product"=>references.Products.Count,_=>references.Skus.Count};
   errors.Add(new(path+"."+field,[],expected,code,new{referenceType=type,rejectedCode=code,isProductCode=type=="sku"&&references.Products.ContainsKey(code),candidates,candidateCount=total,candidatesTruncated=total>candidates.Length}));
  }
  Check(args,"customerCode","$","customer");var position=0;
  foreach(var line in args.GetProperty("lines").EnumerateArray()){
   var path=$"$.lines[{position++}]";Check(line,"skuCode",path,"sku");Check(line,"productCode",path,"product");
  }
  if(errors.Count>0){var first=errors[0];throw new ToolArgumentsException(first.Path,expected:first.Expected,actual:first.Actual,code:"reference_not_in_results",context:first.Context,errors:errors,errorsTruncated:truncated);}
 }
 static void ObserveProductReference(AgentTurnReferences references,Guid product,string code,long version)
 {
  if(references.Versions.GetValueOrDefault("product/"+product)>version)return;
  if(references.Versions.GetValueOrDefault("product/"+product)!=version)
   foreach(var key in references.Skus.Where(p=>p.Value.Product==product).Select(p=>p.Key).ToArray())references.Skus.Remove(key);
  references.Products[code]=product;references.Versions["product/"+product]=version;
 }
 // Only server-persisted, authorized query receipts are replayed. Never parse references
 // from user/assistant text or replay preparation receipts and rollback-only preview ids.
 static void ObserveReferences(AgentTurnReferences references,string tool,JsonElement result)
 {
  if(result.ValueKind!=JsonValueKind.Object||result.TryGetProperty("error",out _)||result.TryGetProperty("code",out var errorCode)&&errorCode.ValueKind==JsonValueKind.String&&!result.TryGetProperty("id",out _))return;
  if(result.TryGetProperty("status",out var status)&&status.GetString() is not("completed" or "partial"))return;
  if(tool=="run_tools"){
   foreach(var child in result.GetProperty("items").EnumerateArray())
    if(child.GetProperty("status").GetString()=="completed")ObserveReferences(references,child.GetProperty("tool").GetString()!,child.GetProperty("result"));
   return;
  }
  void Entity(JsonElement row,string kind)
  {
   if(!row.TryGetProperty("version",out var version)||!row.TryGetProperty("code",out var code)||!row.TryGetProperty("id",out var id))return;
   if(kind=="product")ObserveProductReference(references,id.GetGuid(),code.GetString()!,version.GetInt64());
   else if(references.Versions.GetValueOrDefault(kind+"/"+id.GetGuid())<=version.GetInt64()){references.Customers[code.GetString()!]=id.GetGuid();references.Versions[kind+"/"+id.GetGuid()]=version.GetInt64();}
  }
  void Product(JsonElement detail)
  {
   var product=detail.GetProperty("product");Entity(product,"product");var id=product.GetProperty("id").GetGuid();
   if(references.Versions.GetValueOrDefault("product/"+id)>product.GetProperty("version").GetInt64())return;
   foreach(var sku in detail.GetProperty("specifications").EnumerateArray())Sku(sku,id,Enabled(product,"active"));
  }
  static bool Enabled(JsonElement row,string property)=>!row.TryGetProperty(property,out var active)||active.GetBoolean();
  // 停用项保留维护所需版本，但不登记为可选销售规格；兼容旧的仅启用项回执。
  void Sku(JsonElement row,Guid product,bool productActive)
  {
   var code=row.GetProperty("code").GetString()!;
   if(references.Skus.TryGetValue(code,out var known)&&known.Id==row.GetProperty("id").GetGuid()&&known.Version>row.GetProperty("version").GetInt64())return;
   if(productActive&&Enabled(row,"active"))references.Skus[code]=(product,row.GetProperty("id").GetGuid(),row.GetProperty("version").GetInt64());
   else references.Skus.Remove(code);
  }
  switch(tool){
   case "search_customers":case "list_customers":foreach(var row in result.GetProperty("items").EnumerateArray())Entity(row,"customer");break;
   case "get_customer":Entity(result,"customer");break;
   case "search_products":case "list_products":foreach(var row in result.GetProperty("items").EnumerateArray()){
    Entity(row,"product");var product=row.GetProperty("id").GetGuid();
    if(row.TryGetProperty("matchedSkus",out var matches)&&references.Versions.GetValueOrDefault("product/"+product)<=row.GetProperty("version").GetInt64())
     foreach(var sku in matches.EnumerateArray())Sku(sku,product,Enabled(row,"active"));
   }break;
   case "get_product":Product(result);break;
   case "get_products":foreach(var row in result.GetProperty("items").EnumerateArray())Product(row);break;
   case "search_sales_skus":foreach(var row in result.GetProperty("items").EnumerateArray()){
    var product=row.GetProperty("productId").GetGuid();ObserveProductReference(references,product,row.GetProperty("productCode").GetString()!,row.GetProperty("productVersion").GetInt64());
    if(references.Versions.GetValueOrDefault("product/"+product)>row.GetProperty("productVersion").GetInt64())continue;
    Sku(row,product,Enabled(row,"productActive"));
   }break;
   case "list_product_categories":foreach(var row in result.GetProperty("items").EnumerateArray())
    if(Enabled(row,"active"))references.Categories.Add(row.GetProperty("id").GetGuid());
   break;
  }
 }
 // 并行历史回查仅合并服务器核验过的引用，较早版本不能覆盖较新的观察。
 static void MergeReferences(AgentTurnReferences target,AgentTurnReferences source)
 {
  target.Categories.UnionWith(source.Categories);
  foreach(var item in source.Customers){var key="customer/"+item.Value;var version=source.Versions.GetValueOrDefault(key);if(target.Versions.GetValueOrDefault(key)>version)continue;target.Customers[item.Key]=item.Value;target.Versions[key]=version;}
  foreach(var item in source.Products)ObserveProductReference(target,item.Value,item.Key,source.Versions.GetValueOrDefault("product/"+item.Value));
  foreach(var item in source.Skus){var sku=item.Value;if(target.Versions.GetValueOrDefault("product/"+sku.Product)>source.Versions.GetValueOrDefault("product/"+sku.Product))continue;if(!target.Skus.TryGetValue(item.Key,out var known)||known.Id!=sku.Id||known.Version<=sku.Version)target.Skus[item.Key]=sku;}
 }
 static AgentTurnReferences RestoreReferences(IReadOnlyList<AgentToolResult>? receipts)
 {
  var references=new AgentTurnReferences();
  foreach(var receipt in receipts??[]){
   if(!TryReferenceReceipt(receipt.Result,out var result))continue;
   if(receipt.Tool=="commit_proposal")ObserveCommitResult(references,result);
   else ObserveReferences(references,receipt.Tool,result);
  }
  return references;
 }
 // 可见历史中的真实工具回执同样是依据；不从用户正文、模型文字或摘要猜测标识。
 static AgentTurnReferences RestoreReferences(IReadOnlyList<ChatMessage> messages)
 {
  var receipts=new List<AgentToolResult>();var calls=new Dictionary<string,string>(StringComparer.Ordinal);
  foreach(var content in messages.SelectMany(m=>m.Contents)){
   if(content is FunctionCallContent call){calls[call.CallId]=call.Name;continue;}
   if(content is not FunctionResultContent result||!calls.TryGetValue(result.CallId,out var tool)||!ReusableQuery(tool)&&tool!="commit_proposal")continue;
   var text=result.Result is string value?value:result.Result is JsonElement json?json.ValueKind==JsonValueKind.String?json.GetString():json.GetRawText():null;
   if(!TryReferenceReceipt(text,out var root))continue;
   // 缩略回执不补造缺失字段，仍由已有完整回执或通用回读入口恢复。
   if(root.ValueKind!=JsonValueKind.Object||root.TryGetProperty("resultTruncated",out var truncated)&&truncated.ValueKind==JsonValueKind.True)continue;
   receipts.Add(new(){Tool=tool,Result=text});
  }
  return RestoreReferences(receipts);
 }
 // MAF may record plain-text approval/rejection results. Only complete JSON business
 // receipts provide reference evidence; framework text is neither evidence nor a run failure.
 static bool TryReferenceReceipt([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? text,out JsonElement result)
 {
  result=default;if(string.IsNullOrWhiteSpace(text))return false;
  try{using var json=JsonDocument.Parse(text);if(json.RootElement.ValueKind!=JsonValueKind.Object)return false;result=json.RootElement.Clone();return true;}
  catch(JsonException){return false;}
 }
 static void CheckReferenceVersion(AgentTurnReferences references,string kind,Guid id,long current,string path)
 {
  if(references.Versions.TryGetValue(kind+"/"+id,out var observed))BusinessExecutor.Version(current,observed,new{kind,id,path,refreshTool=kind=="customer"?"get_customer":"get_product",arguments=new{id}});
 }
}
