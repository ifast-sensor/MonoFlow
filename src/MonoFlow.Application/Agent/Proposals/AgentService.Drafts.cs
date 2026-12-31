using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // References come only from authorized tool receipts, never from assistant prose.
 sealed class AgentTurnReferences
 {
  public HashSet<Guid> Categories {get;}=[];
  public Dictionary<string,Guid> Customers {get;}=new(StringComparer.Ordinal);
  public Dictionary<string,Guid> Products {get;}=new(StringComparer.Ordinal);
  public Dictionary<string,(Guid Product,Guid Id,long Version)> Skus {get;}=new(StringComparer.Ordinal);
  public Dictionary<string,long> Versions {get;}=new(StringComparer.Ordinal);
  public AgentTurnReferences Copy()
  {
   var copy=new AgentTurnReferences();copy.Categories.UnionWith(Categories);
   foreach(var item in Customers)copy.Customers.Add(item.Key,item.Value);
   foreach(var item in Products)copy.Products.Add(item.Key,item.Value);
   foreach(var item in Skus)copy.Skus.Add(item.Key,item.Value);
   foreach(var item in Versions)copy.Versions.Add(item.Key,item.Value);
   return copy;
  }
 }
 const string OwnerFromDocument="优先采用用户指定的负责人，否则按原件明确的我方业务负责人或经办人，用 search_people 唯一匹配本公司启用账号。姓名重名、查不到或所属一方不清时先询问；客户联系人和仅盖章签字的人不能据此认定为我方负责人。";
 static JsonNode OwnerField(string fallback)=>JsonSerializer.SerializeToNode(new{type=new[]{"string","null"},format="uuid",description=OwnerFromDocument+fallback})!;
 static JsonElement CreateDraftSchema(string kind)
 {
  var schema=JsonNode.Parse("""
  {"type":"object","additionalProperties":false,"properties":{"customerCode":{"type":"string","description":"已授权 search_customers 返回或组合前项新建客户返回的 code，非 UUID"},"date":{"type":"string","format":"date","description":"业务日期 yyyy-MM-dd"},"terms":{"type":"string","description":"整单条款，无条款填空字符串；订单顶层没有 description，行交付说明写 lines[].description"},"discountReason":{"type":"string"},"negotiatedGross":{"type":["number","null"]},"lines":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"object","additionalProperties":false,"properties":{"productCode":{"type":"string","description":"已授权 search_products 返回或组合前项新建型号返回的 code，非 UUID"},"quantity":{"type":"number","minimum":0.01,"description":"本行最终订购数量；人天/小时支持两位小数，其他单位为整数"},"unitPrice":{"type":["number","null"]},"discountPercent":{"type":"number","minimum":0,"maximum":100},"taxRate":{"type":"number","description":"来源明确的税率百分比；未约定填 JSON null，工具返回 needs_input，不生成可确认卡片。不得根据常见税率、单价或其他单据猜测；0 也必须有明确依据"},"deliveryDate":{"type":["string","null"],"format":"date","description":"本行交期 yyyy-MM-dd，可选；未约定时省略或填 JSON null，直接继续准备草稿，无需为留空追问。不得推测日期，后续可补填。交期只属于明细行"}},"required":["productCode","quantity","unitPrice","discountPercent","taxRate","deliveryDate"]}}},"required":["customerCode","date","terms","discountReason","negotiatedGross","lines"]}
  """)!;
  // This explanation is conditional business input. A normal system-price draft
  // has no adjustment to explain; the sales boundary still requires it for overrides.
  schema["properties"]!["discountReason"]!["type"]=new JsonArray("string","null");
  schema["properties"]!["ownerId"]=OwnerField("无明确人选时才省略，由当前执行人担任。");
  schema["properties"]!["date"]!["description"]="业务日期 yyyy-MM-dd；有合同或订单附件时取附件上明确的单据日期，不把签署日或今天当作默认；日期不明先询问";
  AddCommercialAdjustmentSchema(schema["properties"]!,true);
  schema["properties"]!["title"]=new JsonObject{["type"]="string",["maxLength"]=120,["description"]="业务标题，优先采用用户标题或原件明确项目名，超长保留核心名称；不以文件名或正文代替。未明确时省略/空字符串，由系统按客户和主要产品生成。"};
  AddCommercialLineSchema(schema["properties"]!["lines"]!["items"]!["properties"]!);
  var item=schema["properties"]!["lines"]!["items"]!;
  schema["properties"]!["priceBasis"]=CommercialPriceBasisSchema();
  AddCommercialPriceSchema(item["properties"]!,true);
  item["properties"]!["skuCode"]=JsonSerializer.SerializeToNode(new{type=new[]{"string","null"},description="已授权完整查询回执或组合前项 specifications 返回的 SKU code，非产品编码/UUID；可见历史完整回执有效，正文或摘要不算依据。按用户或原件明确规格选择，不凭默认标记、历史或价差猜选。与 productCode 二选一，未选项省略/null。"});
  item["properties"]!["productCode"]!["type"]=new JsonArray("string","null");
  item["properties"]!["productCode"]!["description"]="无基础 SKU 的定制规格或刚创建产品的默认规格使用已授权 search_products 返回或组合前项创建返回的产品 code；不是销售 SKU 编码。与 skuCode 二选一，指定标准规格时同时传 specificationId";
  var required=item["required"]!.AsArray();required.Remove(required.First(n=>n!.GetValue<string>()=="productCode"));required.Remove(required.First(n=>n!.GetValue<string>()=="deliveryDate"));
  if(kind=="quotation")
  {
   schema["properties"]!["validUntil"]=new JsonObject{["type"]="string",["format"]="date",["description"]="报价有效期 yyyy-MM-dd，必填，不能为 null 或空字符串"};
   schema["required"]!.AsArray().Add("validUntil");
  }
  return JsonSerializer.SerializeToElement(schema);
 }
 static async Task<CommercialDraft> ReadNewCommercialDraft(IWorkspace db,Actor executor,IReadOnlyList<Actor> audience,JsonElement args,AgentTurnReferences references,string kind,AgentGuard guard)
 {
  string[] fields=kind=="quotation"?["customerCode","date","validUntil","terms","discountReason","negotiatedGross","lines"]:["customerCode","date","terms","discountReason","negotiatedGross","lines"];
  // 标题是自由文本，模型不总是有依据：只在用户说明了项目/设备名称时才提交。
  CheckOptional(args,fields,"contact","title","priceBasis","ownerId");
  CheckCommercialReferences(args,references);
  var customerCode=ReadText(args.GetProperty("customerCode"),"$.customerCode");
  var customerId=references.Customers[customerCode];
  var customer=await db.CustomerAsync(executor.CompanyId,customerId)??throw new RuleViolation("客户已不存在，请重新查询。");
  ResourceAuthorization.For("customer",customer.Access).RequireAll(audience);
  CheckReferenceVersion(references,"customer",customer.Id,customer.Version,"$.customerCode");
  if(customer.Code!=customerCode||!customer.Active)throw new RuleViolation("客户编码或启用状态已变化，请重新查询。");
  CommercialDraft draft=kind=="quotation"?new QuoteDraft{ValidUntil=ReadDate(args.GetProperty("validUntil"),"$.validUntil",false)!.Value}:new OrderDraft();
  draft.OwnerId=ReadOwner(args,guard);draft.Contact=ReadContact(args);draft.CustomerId=customer.Id;draft.Date=ReadDate(args.GetProperty("date"),"$.date",false)!.Value;
  draft.PriceBasis=args.TryGetProperty("priceBasis",out var basis)?ReadText(basis,"$.priceBasis"):PricingCalculator.Inclusive;
  draft.Title=args.TryGetProperty("title",out var title)&&title.ValueKind!=JsonValueKind.Null?ReadText(title,"$.title"):"";
  draft.Terms=ReadText(args.GetProperty("terms"),"$.terms");var reason=args.GetProperty("discountReason");draft.DiscountReason=reason.ValueKind==JsonValueKind.Null?"":ReadText(reason,"$.discountReason");
  draft.NegotiatedGross=ReadNumber(args.GetProperty("negotiatedGross"),"$.negotiatedGross",true);
  var lines=args.GetProperty("lines");if(lines.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.lines","明细数组，例如 [{...}]",lines);
  if(lines.GetArrayLength() is <1 or >100)throw new RuleViolation("请填写 1～100 行完整明细。");
  var position=0;
  foreach(var line in lines.EnumerateArray())
  {
   var path=$"$.lines[{position++}]";CheckOptional(line,["quantity","unitPrice","discountPercent","taxRate"],"deliveryDate","skuCode","productCode","specificationId","customSpecifications","groupName","description","grossUnitPrice");
   var bySku=line.TryGetProperty("skuCode",out var skuValue)&&skuValue.ValueKind!=JsonValueKind.Null;
   var byProduct=line.TryGetProperty("productCode",out var productValue)&&productValue.ValueKind!=JsonValueKind.Null;
   if(bySku==byProduct)throw new ToolArgumentsException(path,expected:"有基础 SKU 提供 skuCode，无基础 SKU 提供 productCode，二选一",actual:"未选择或重复提供销售标识");
   Guid productId;string code; (Guid Product,Guid Id,long Version) selected=default;
   if(bySku){code=ReadText(skuValue,path+".skuCode");selected=references.Skus[code];productId=selected.Product;}
   else{
    code=ReadText(productValue,path+".productCode");
    productId=references.Products[code];
   }
   audience.RequireAll("product.view");audience.RequireAll("product.price.read");
   var product=await db.ProductAsync(executor.CompanyId,productId,true)??throw new RuleViolation("型号已不存在，请重新查询。");
   CheckReferenceVersion(references,"product",product.Id,product.Version,path+(bySku?".skuCode":".productCode"));
   if((!bySku&&product.Code!=code)||!product.Active)throw new RuleViolation("产品编码或启用状态已变化，请重新查询。");
   var quantity=ReadNumber(line.GetProperty("quantity"),path+".quantity",false)!.Value;
   var input=new QuoteLineInput{ProductId=product.Id,Quantity=quantity};ReadCommercialLineOptions(line,input,guard);
   if(bySku){
    if(input.SpecificationId is Guid explicitId&&explicitId!=selected.Id)throw new RuleViolation("skuCode 与指定规格不一致，请核对后重新准备。");
    var sku=(await db.ProductSpecificationsAsync(executor.CompanyId,productId,true)).SingleOrDefault(s=>s.Id==selected.Id&&s.Active&&s.Code==code)??throw new RuleViolation("SKU 已变化或不可销售，请重新查询。");BusinessExecutor.Version(sku.Version,selected.Version,new{kind="sku",id=sku.Id,path=path+".skuCode",refreshTool="search_sales_skus",arguments=new{search=code}});input.SpecificationId=sku.Id;input.SpecificationVersion=sku.Version;
   }
   else if(input.SpecificationId is null&&input.CustomSpecifications is null&&(await db.ProductSpecificationsAsync(executor.CompanyId,productId,false)).Count(s=>s.Active)>1)
    throw new MissingInputException([new(path+".skuCode","销售 SKU")]);
   var taxRate=ReadNumber(line.GetProperty("taxRate"),path+".taxRate",true);
   var grossPrice=ReadGrossUnitPrice(line,path);var netPrice=ReadNumber(line.GetProperty("unitPrice"),path+".unitPrice",true);
   if(grossPrice is null&&netPrice is null){
    var tier=await SalesService.ResolveSystemPrice(db,executor,product,input);
    if(taxRate.HasValue&&tier.TaxRate.HasValue&&taxRate!=tier.TaxRate)throw new ToolArgumentsException(path+".taxRate",expected:"采用 SKU 价目时使用其税率，若另有成交约定请明确填写本单价格",context:new{skuTaxRate=tier.TaxRate,requestedTaxRate=taxRate});
    grossPrice=tier.GrossUnitPrice;netPrice=tier.NetUnitPrice;taxRate??=tier.TaxRate;
   }
   taxRate??=ProductKinds.DefaultTaxRate(product.Kind);
   var unitPrice=grossPrice is {} gross?PricingCalculator.NetUnitPrice(gross,taxRate):netPrice!.Value;
   draft.Lines.Add(new(){ProductId=product.Id,Kind=product.Kind,Unit=product.Unit,GroupName=input.GroupName,Description=input.Description,Quantity=quantity,SpecificationId=input.SpecificationId,SpecificationVersion=input.SpecificationVersion,CustomSpecifications=input.CustomSpecifications,UnitPrice=unitPrice,GrossUnitPrice=grossPrice,DiscountPercent=ReadNumber(line.GetProperty("discountPercent"),path+".discountPercent",false)!.Value,TaxRate=taxRate,DeliveryDate=line.TryGetProperty("deliveryDate",out var deliveryDate)?ReadOptionalDate(deliveryDate,path+".deliveryDate"):null});
  }
  return draft;
 }
 static JsonNode CommercialPriceBasisSchema()=>JsonSerializer.SerializeToNode(new{type="string",@enum=new[]{PricingCalculator.Inclusive,PricingCalculator.Exclusive},description="显示口径：inclusive 含税（新建默认），exclusive 未税；切换不改成交金额，也不改变 grossUnitPrice 含税、unitPrice 未税的字段含义。"})!;
 static void AddCommercialAdjustmentSchema(JsonNode properties,bool create)
 {
  properties["discountReason"]!["description"]=(create?"无价格调整时填空字符串或 null，无需追问；":"省略保留原说明；无价格调整时可清空。")+"手工调价、折扣或整单优惠须说明依据；指定合同可直接写约定及来源，不另问目录价差。保留其他调价时仍须原因。";
  properties["negotiatedGross"]!["description"]="最终含税整单优惠总额，非减免额；按比例影响所有行，不适用于部分行打包价。"+(create?"无整单优惠填 JSON null；":"省略保留，null 明确取消整单优惠；")+"不用于凑税额尾差；优先沿用原含税单价。原合计、0、空字符串不能代替 null。";
 }
 static void AddCommercialPriceSchema(JsonNode properties,bool systemPrice)
 {
  properties["discountPercent"]!["description"]="约定的本行减免百分比，最多两位小数：九折填 10，无折扣填 0，null 表示未知须补充。不得从目录价差、分期或后续收费推导。明确免费交付可保留数量和零价；是否属于本单依据交付范围。整单优惠用 negotiatedGross。";
  properties["grossUnitPrice"]=JsonSerializer.SerializeToNode(new{type=new[]{"number","null"},minimum=0,maximum=999999999999m,description="明确的折扣前含税单价，最多六位小数；unitPrice=null。沿用原含税价，由系统换算，不自行除税凑尾差。打包价仅按明确行价或分摊依据拆分，不按目录比例推算或影响其他行。未指定时省略/null；税率和口径缺依据时核对后询问。"});
  properties["unitPrice"]!["type"]=new JsonArray("number","null");
  if(systemPrice){properties["taxRate"]!["type"]=new JsonArray("number","null");properties["taxRate"]!["description"]="税率百分比；两种单价均为 null 时优先沿用 SKU 价目税率。新建税率填 null 时，无价目税率则默认实物 13%、服务 6%；有其他约定填明确数字，0 表示零税率。";}
  properties["unitPrice"]!["description"]="明确的折扣前未税单价，最多六位小数；与 grossUnitPrice 仅一项为数字。原价含税时填 null 并用 grossUnitPrice，不自行反算；口径不明先核对。"+(systemPrice?"两者均为 null 时按 SKU、数量取标准价及税率；0 仅代表明确免费。":"修改须提供一种价格：优先沿用原 grossUnitPrice 并令 unitPrice=null，否则沿用原 unitPrice；不自动换标准价。");
 }
 static decimal? ReadGrossUnitPrice(JsonElement line,string path)
 {
  var gross=line.TryGetProperty("grossUnitPrice",out var value)?ReadNumber(value,path+".grossUnitPrice",true):null;
  if(gross.HasValue&&line.GetProperty("unitPrice").ValueKind!=JsonValueKind.Null)throw new ToolArgumentsException(path+".unitPrice",expected:"填写含税单价 grossUnitPrice 时，unitPrice 必须为 null，不能同时提供两个价格");
  return gross;
 }
 static Guid? ReadOwner(JsonElement args,AgentGuard guard,string path="$.ownerId")
 {
  if(!args.TryGetProperty("ownerId",out var value)||value.ValueKind==JsonValueKind.Null)return null;
  var id=ReadReference(value,path);
  if(!guard.People.Contains(id))throw new ToolArgumentsException(path,expected:"已通过 search_people 核对的本公司启用账号",actual:"负责人引用尚未查询");
  return id;
 }
 static string ReadText(JsonElement value,string path)=>value.ValueKind==JsonValueKind.String?value.GetString()!:throw ArgumentError(path,"字符串，清空时使用空字符串",value);
 static DateOnly? ReadDate(JsonElement value,string path,bool nullable)
 {
  if(nullable&&value.ValueKind==JsonValueKind.Null)return null;
  if(value.ValueKind==JsonValueKind.String&&DateOnly.TryParseExact(value.GetString(),"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date))return date;
  throw ArgumentError(path,nullable?"yyyy-MM-dd 日期字符串，未指定只能使用 JSON null":"必填 yyyy-MM-dd 日期字符串",value);
 }
 static decimal? ReadNumber(JsonElement value,string path,bool nullable)
 {
  if(nullable&&value.ValueKind==JsonValueKind.Null)return null;
  // Preserve the existing exact-decimal numeric-string compatibility, never currency text or defaults.
  try{var number=value.Deserialize<decimal>(Json);return number;}catch(JsonException){throw ArgumentError(path,nullable?"数字，未指定使用 JSON null":"数字，不带货币或单位",value);}
 }
}
