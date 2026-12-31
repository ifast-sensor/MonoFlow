using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 sealed record MissingField(string Path,string Label);
 sealed class MissingInputException(IReadOnlyList<MissingField> fields):Exception {public IReadOnlyList<MissingField> Fields{get;}=fields;}
 static readonly IReadOnlyDictionary<string,string> InputLabels=new Dictionary<string,string>{["code"]="编码",["name"]="名称",["customerType"]="客户类型",["categoryId"]="产品分类",["parentId"]="上级分类",["unit"]="单位",["contact"]="商务联系人",["contactName"]="联系人",["taxNo"]="税号",["customerCode"]="客户编码",["date"]="单据日期",["validUntil"]="报价有效期",["lines"]="明细",["productCode"]="产品编码",["skuCode"]="SKU 编码",["quantity"]="数量",["unitPrice"]="未税单价",["discountPercent"]="行折扣",["taxRate"]="税率",["orderId"]="来源订单",["orderItemId"]="来源订单行",["title"]="标题",["payments"]="付款约定",["label"]="付款节点名称",["trigger"]="付款触发条件",["amount"]="付款金额",["recipient"]="收货人",["phone"]="收货电话",["address"]="收货地址",["changes"]="修改内容",["containsPrices"]="是否含价格",["blocks"]="内容段落",["columns"]="表头",["rows"]="表格行",["sources"]="来源单据",["layout"]="版式"};
 // The original schema is the single source of truth. Existing nullable fields retain their
 // declared meaning (system price, unset date, removed discount); only non-nullable scalar inputs
 // gain an explicit unknown representation. Optional omitted update properties remain omitted.
 static AgentTool WithUnknownInputs(AgentTool tool)
 {
  if(!tool.SupportsRevision||tool.Batchable)return tool;
  var schema=JsonNode.Parse(tool.Schema.GetRawText())!;
  // Unknown scalar inputs use null; optional inputs can be omitted. The shared prompt explains this once.
  void Visit(JsonNode node,bool root=false,bool required=true)
  {
   if(node is not JsonObject)return;
   if(!root&&node["type"] is JsonNode type){var types=type is JsonArray array?array.Select(x=>x!.GetValue<string>()).ToList():[type.GetValue<string>()];
    if(!types.Contains("null")&&!types.Contains("object")&&!types.Contains("array"))
    {
     if(required){types.Add("null");node["type"]=new JsonArray(types.Select(t=>(JsonNode?)JsonValue.Create(t)).ToArray());if(node["enum"] is JsonArray choices)choices.Add((JsonNode?)null);}
    }
   }
   if(node["properties"] is JsonObject properties)
   {
    // An absent or empty required list means nothing is required, which is the reading the server-side validator
    // already uses. Treating it as "all required" advertised 未知填 null on fields the handler rejects as null —
    // prepare_product_brand's changes was one of them — so the model was taught a shape the tool then refused.
    var declared=node["required"] is JsonArray names?names.Select(x=>x!.GetValue<string>()).ToArray():[];
    foreach(var property in properties)Visit(property.Value!,required:declared.Contains(property.Key));
   }
   if(node["items"] is JsonNode items)Visit(items);
   foreach(var branch in new[]{"then","else"})if(node[branch] is JsonObject conditional)Visit(conditional,true);
  }
  Visit(schema,true);
  return tool with{Schema=JsonSerializer.SerializeToElement(schema)};
 }
 internal static void ValidateKnownInputs(JsonElement schema,JsonElement args)
 {
  CheckToolFields(schema,args);
  var missing=new List<MissingField>();
  void Visit(JsonElement definition,JsonElement value,string path,string label,bool required)
  {
   definition=EffectiveToolSchema(definition,value);
   if(value.ValueKind==JsonValueKind.Null)
   {
    // Required model-facing scalars allow null for unknown business values:
    // a required one becomes needs_input and an optional one keeps the existing inherit rule.
    // Object and array fields are never given that null meaning, so null on them is a shape error
    // (contact:null must not be reported as "the user still owes a contact").
    var declared=definition.TryGetProperty("type",out var type)?(type.ValueKind==JsonValueKind.Array?type.EnumerateArray().Select(t=>t.GetString()!).ToArray():[type.GetString()!]):[];
    if(declared.Contains("null"))return;
    if(required||!(declared.Contains("object")||declared.Contains("array"))){missing.Add(new(path,label));return;}
    throw path.EndsWith(']')?ArgumentError(path,label+"的每一项须为 "+string.Join(" 或 ",declared),value)
     :ArgumentError(path,label+"须为 "+string.Join(" 或 ",declared)+"；选填字段省略该键即可，null 不表示省略",value);
   }
   // A quoted "true" is the model hedging on a field it cannot observe. Nothing used to say so: the raw
   // record deserializer rejected it and reported "JSON 值无法解析", which left the model guessing spellings
   // round after round. Naming the accepted shape is what lets the next call be correct.
   if(value.ValueKind==JsonValueKind.String&&DeclaresType(definition,"boolean"))throw ArgumentError(path,label+"须为不带引号的 JSON 布尔值 true 或 false",value);
   if(value.ValueKind==JsonValueKind.Object&&definition.TryGetProperty("properties",out var properties)){
    var declared=definition.TryGetProperty("required",out var requiredNames)?requiredNames.EnumerateArray().Select(p=>p.GetString()!).ToArray():[];
    foreach(var property in value.EnumerateObject())Visit(properties.GetProperty(property.Name),property.Value,path+"."+property.Name,InputLabels.GetValueOrDefault(property.Name,property.Name),declared.Contains(property.Name));
   }
   else if(value.ValueKind==JsonValueKind.Array&&definition.TryGetProperty("items",out var items)){var i=0;foreach(var item in value.EnumerateArray())Visit(items,item,$"{path}[{i++}]",label,false);}
  }
  Visit(schema,args,"$","工具参数",true);if(missing.Count>0)throw new MissingInputException(missing);
 }
 static bool DeclaresType(JsonElement definition,string type)=>definition.TryGetProperty("type",out var declared)&&(declared.ValueKind==JsonValueKind.String?declared.GetString()==type:declared.EnumerateArray().Any(name=>name.GetString()==type));
}
