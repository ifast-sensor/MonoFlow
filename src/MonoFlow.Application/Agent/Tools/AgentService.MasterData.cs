using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // Per tool invocation, spanning only its bounded transaction retries. Independent calls
 // never share reservations; every replay still revalidates customer data and permissions.
 sealed class PreparationReservations:IDisposable
 {
  static readonly AsyncLocal<PreparationReservations?> active=new();
  readonly PreparationReservations? previous=active.Value;
  readonly Dictionary<(Guid Company,int Position),(SalesCustomerCreate Input,SalesCustomerDraft Draft)> customers=[];
  int position;
  public PreparationReservations()=>active.Value=this;
  public void Reset()=>position=0;
  public static SalesCustomerDraft Customer(Guid company,SalesCustomerCreate input)
  {
   var scope=active.Value;if(scope is null)return new(Guid.NewGuid(),input);
   var key=(company,scope.position++);
   if(scope.customers.TryGetValue(key,out var prior)&&prior.Input==input)return prior.Draft;
   var draft=new SalesCustomerDraft(Guid.NewGuid(),input);scope.customers[key]=(input,draft);return draft;
  }
  public static void Remember(SalesCustomerDraft draft)
  {
   var scope=active.Value;if(scope is null)return;
   foreach(var pair in scope.customers.Where(p=>p.Value.Draft.Id==draft.Id).ToArray())scope.customers[pair.Key]=(pair.Value.Input,draft);
  }
  public void Dispose()=>active.Value=previous;
 }
 static object ProductKindField()=>new{type="string",@enum=new[]{"goods","service"},description="目录类型：goods 实物、service 服务，与分类独立。服务复用规格和价格，可按适用参数建立不同 SKU；不参与实物发货。新增省略为 goods；修改省略保留原值。"};
 static object ProductBrandField()=>new{type=new[]{"string","null"},format="uuid",description="厂商／品牌目录的真实 id，来自 list_product_brands；null 表示不选择。修改时省略保留，新增时省略预选默认项；不能用名称代替 id。"};
 static void AddMasterDataTools(Actor a,List<AgentTool> tools)
 {
  if(a.Can("customer.view",new(a.CompanyId,a.Id))&&a.Can("customer.write",new(a.CompanyId,a.Id)))tools.Add(new("prepare_customer","准备新建客户的提案。先搜索已有客户；无匹配且符合用户业务目标时可准备新客户，已匹配或停用候选不能重复新建。名称来自用户或资料；编码未指定用空字符串，由服务端生成。客户名称是唯一必填资料。其他资料缺失时可省略，不阻塞建客户，不要求用户补齐整套资料；只写明确资料，不填占位值。提交后才保存；可作为组合中后续订单的来源。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"code":{"type":["string","null"],"description":"可选内部编码；省略或空字符串由服务端生成"},"name":{"type":"string","description":"客户名称，唯一必填资料"},"customerType":{"type":["string","null"],"enum":["企业","个人","其他",null],"description":"可选，沿用新建客户的默认企业类型；明确为个人或其他时填写对应类型"},"contactName":{"type":["string","null"],"description":"选填，原文或用户未提供时省略"},"phone":{"type":["string","null"],"description":"选填，原文或用户未提供时省略；填写电话须有联系人姓名"},"email":{"type":["string","null"],"description":"选填，原文或用户未提供时省略；填写邮箱须有联系人姓名"},"taxNo":{"type":["string","null"],"description":"选填，未提供时省略"},"address":{"type":["string","null"],"description":"选填，未提供时省略"}},"required":["name"]}""")));
  var customerIndex=tools.FindIndex(t=>t.Name=="prepare_customer");
  if(customerIndex>=0){var tool=tools[customerIndex];var schema=System.Text.Json.Nodes.JsonNode.Parse(tool.Schema.GetRawText())!;foreach(var field in new[]{"accountName","bankName","bankAccount","bankCode"})schema["properties"]![field]=JsonSerializer.SerializeToNode(BankToolField(field));tools[customerIndex]=tool with{Schema=JsonSerializer.SerializeToElement(schema)};}
  if(a.Has("product.view"))tools.Add(new("list_product_categories","查询产品分类、上下级关系、启停状态及允许单位，只读。创建型号或子分类时只使用启用分类；同名停用分类不要重复新建。指定 categoryId 时返回该分类的参数定义（含 id、编码、类型、单位、必填和版本）。本次回执登记分类版本；指定 categoryId 时同时登记该分类的定义版本，是 prepare_parameter_definition、分类修改以及分类/参数删除的引用依据；不返回型号参数值。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"categoryId":{"type":["string","null"],"format":"uuid","description":"可选：查看该分类的参数定义；省略只返回分类目录"}},"required":[]}""")));
  if(a.Has("product.view")&&a.Has("product.write"))tools.Add(new("prepare_product","准备新建产品及默认 SKU 的提案。产品承载共用资料，SKU 是报价与订单选择的销售规格；同一产品的不同配置使用 prepare_product_specifications 增加 SKU。先搜索现有产品：同族已存在就复用，不另建。新建时 code 与 skuCode 沿用同类目同系列现有编码的前缀、分段与写法，名称沿用同类现有叫法；用户或原件明确给出的型号编码写入 skuCode，但编码只允许字母、数字、点、下划线、斜线和短横线，服务端统一转大写；原文含中文或其他不允许字符时，把原文放在 name 或别名，不要塞进编码。仅在确无同族时留空，此时服务端生成 P-/SKU- 加随机码，不含任何惯例。categoryId 来自已查询的启用分类或组合前项新建分类，unit 必须明确且属于允许单位。型号保存后可另行提交名称或客户叫法作为别名，经审核后参与产品识别；不能在同一提案里把尚未保存的型号作为别名对象。unitPrice 与 grossUnitPrice 均为空建立未定价的默认 SKU；建立价目优先填写 grossUnitPrice（含税原价）及 taxRate（省略默认实物 13%、服务 6%），unitPrice=null；未税价才填 unitPrice。设置价目需要价格读写权限。合同成交价写入订单，不自动设置为通用价目。提交后才保存；组合后续可引用本项 code。",JsonSerializer.SerializeToElement(new{type="object",additionalProperties=false,properties=new{code=new{type=new[]{"string","null"},maxLength=60,pattern="^[A-Za-z0-9][A-Za-z0-9._/-]*$",description="可选内部产品编码；只允许字母、数字、点、下划线、斜线和短横线，最多 60 字符，服务端统一转大写；省略、null 或空字符串自动生成"},skuCode=new{type=new[]{"string","null"},maxLength=60,pattern="^[A-Za-z0-9][A-Za-z0-9._/-]*$",description="默认 SKU 的销售编码；只允许字母、数字、点、下划线、斜线和短横线，最多 60 字符，服务端统一转大写；省略、null 或空字符串由服务端生成"},name=new{type="string"},description=new{type="string",maxLength=4000,description="产品共用说明；选填，省略为空。订单专属交付要求写在订单明细 description。"},categoryId=new{type="string",format="uuid",description="已查询启用分类的 id UUID，或组合前项新建分类的 key.id，不是分类名称"},kind=ProductKindField(),unit=new{type="string",@enum=ProductUnits.All},unitPrice=new{type=new[]{"number","null"}},brandId=ProductBrandField(),tags=new{type="array",maxItems=ProductTags.MaxCount,items=new{type="string",maxLength=ProductTags.MaxLength},description="可选产品标签，未提供时留空"}},required=new[]{"name","categoryId","unit","unitPrice"}})));
  var productIndex=tools.FindIndex(t=>t.Name=="prepare_product");
  if(productIndex>=0){var tool=tools[productIndex];var schema=System.Text.Json.Nodes.JsonNode.Parse(tool.Schema.GetRawText())!;var fields=PriceTiersSchema()["items"]!["properties"]!;foreach(var field in new[]{"unitPrice","grossUnitPrice","taxRate"})schema["properties"]![field]=fields[field]!.DeepClone();tools[productIndex]=tool with{Schema=JsonSerializer.SerializeToElement(schema)};}
 }
 static async Task<(string Text,bool Prepared)> PrepareMasterData(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentTurnReferences references,string kind)
 {
  object draft;object preview;
  if(kind=="customer"){
   CheckOptional(args,["name"],"code","customerType","contactName","phone","email","taxNo","address","accountName","bankName","bankAccount","bankCode");
   string Optional(string key,string fallback="")=>args.TryGetProperty(key,out var value)&&value.ValueKind!=JsonValueKind.Null?ReadText(value,"$."+key):fallback;
   var input=new SalesCustomerCreate(Optional("code"),ReadText(args.GetProperty("name"),"$.name"),Optional("customerType","企业"),Optional("contactName"),Optional("phone"),Optional("email")){TaxNo=Optional("taxNo"),Address=Optional("address"),AccountName=Optional("accountName"),BankName=Optional("bankName"),BankAccount=Optional("bankAccount"),BankCode=Optional("bankCode")};var d=PreparationReservations.Customer(executor.CompanyId,input);try{preview=await SalesMasterDataService.PrepareCustomerAsync(db,executor,d);}catch(MasterDataConflictException conflict){foreach(var candidate in conflict.Candidates){var existing=await db.CustomerAsync(executor.CompanyId,candidate.Id);if(existing is null||audience.Any(v=>!ResourceAuthorization.For("customer",existing.Access).Can(v,"customer.view")))throw new RuleViolation("匹配客户不在会话共同可见范围，请由负责人核对。");}throw;}draft=d;
  }else{
   CheckOptional(args,["name","categoryId","unit","unitPrice"],"code","skuCode","tags","brandId","kind","description","grossUnitPrice","taxRate");
   string Optional(string key,string fallback="")=>args.TryGetProperty(key,out var value)&&value.ValueKind!=JsonValueKind.Null?ReadText(value,"$."+key):fallback;
   var price=args.GetProperty("unitPrice");var unitPrice=price.ValueKind==JsonValueKind.Null?(decimal?)null:ReadNumber(price,"$.unitPrice");
   List<string>? tagValues=null;
   if(args.TryGetProperty("tags",out var tagNode))
   {
    if(tagNode.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.tags","字符串数组，例如 [\"试验用\"]；未提供时省略该键，null 不表示省略",tagNode);
    tagValues=[];var position=0;foreach(var tag in tagNode.EnumerateArray())tagValues.Add(ReadText(tag,$"$.tags[{position++}]"));
   }
   var input=new SalesProductCreate(Optional("code"),ReadText(args.GetProperty("name"),"$.name"),ReadReference(args.GetProperty("categoryId"),"$.categoryId"),ReadText(args.GetProperty("unit"),"$.unit"),unitPrice){GrossUnitPrice=ReadGrossUnitPrice(args,"$"),TaxRate=args.TryGetProperty("taxRate",out var rate)&&rate.ValueKind!=JsonValueKind.Null?ReadNumber(rate,"$.taxRate"):null,Description=Optional("description"),Kind=Optional("kind",ProductKinds.Goods),SkuCode=Optional("skuCode"),Tags=tagValues?.ToArray()??[],BrandId=args.TryGetProperty("brandId",out var brand)&&brand.ValueKind!=JsonValueKind.Null?ReadReference(brand,"$.brandId"):args.TryGetProperty("brandId",out _)?null:(await db.ProductBrandsAsync(executor.CompanyId)).SingleOrDefault(b=>b.Default&&b.Active)?.Id};
   if(!references.Categories.Contains(input.CategoryId))throw new ToolArgumentsException("$.categoryId",expected:"已查询的启用分类；先调用 list_product_categories",actual:"分类尚未查询");
   var d=new SalesProductDraft(Guid.NewGuid(),input);preview=await SalesMasterDataService.PrepareProductAsync(db,executor,d);draft=d;
  }
  if(draft is SalesCustomerDraft customerDraft&&preview is SalesCustomerPreview customerPreview)
   {draft=customerDraft with{Input=customerDraft.Input with{Code=customerPreview.Code}};PreparationReservations.Remember((SalesCustomerDraft)draft);}
  foreach(var viewer in audience)MasterDataRead(viewer,kind,executor.Id,preview is SalesProductPreview p&&p.UnitPrice.HasValue);
  var payload=JsonSerializer.Serialize(draft,draft.GetType());var previewJson=JsonSerializer.Serialize(preview,preview.GetType());
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=running.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Payload=payload,Preview=previewJson})});
  return("基础资料提案已准备，等待确认，尚未保存。",true);
 }
 static void MasterDataRead(Actor viewer,string kind,Guid owner,bool price)
 {if(kind=="customer")viewer.Require("customer.view",new(viewer.CompanyId,owner));else{viewer.Require("product.view");if(price)viewer.Require("product.price.read");}}
 static async Task CheckMasterDataProposal(IWorkspace db,Actor viewer,AgentProposal p)
 {
  if(p.Kind=="customer"&&p.State=="confirmed"&&p.ResultId is Guid customerId){var c=await db.CustomerAsync(viewer.CompanyId,customerId)??throw new RuleViolation("客户已不存在。");ResourceAuthorization.For("customer",c.Access).Require(viewer,"customer.view");return;}
  MasterDataRead(viewer,p.Kind,p.ExecutorUserId!.Value,p.Kind=="product"&&JsonSerializer.Deserialize<SalesProductPreview>(p.PreviewJson)!.UnitPrice.HasValue);
  if(p.Kind=="product"&&p.State=="confirmed"&&p.ResultId is Guid id&&await db.ProductAsync(viewer.CompanyId,id,false) is null)throw new RuleViolation("产品已不存在。");
 }
 static async Task<Guid> ConfirmMasterData(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  object preview;try{preview=p.Kind=="customer"?(object)await SalesMasterDataService.PrepareCustomerAsync(db,a,CustomerProposalDraft(p)):await SalesMasterDataService.PrepareProductAsync(db,a,JsonSerializer.Deserialize<SalesProductDraft>(p.PayloadJson)!);}catch(MasterDataConflictException){throw new RuleViolation("已出现匹配的客户或产品，整组未保存，请重新查询并准备。","operation_conflict");}
  if(Hash(new{p.Kind,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview,preview.GetType())})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=p.Kind=="customer"?await SalesMasterDataService.SaveCustomerWithinAsync(db,a,CustomerProposalDraft(p),p.Id):await SalesMasterDataService.SaveProductWithinAsync(db,a,JsonSerializer.Deserialize<SalesProductDraft>(p.PayloadJson)!,p.Id);
  var code=p.Kind=="customer"?((SalesCustomerPreview)preview).Code:((SalesProductPreview)preview).Code;
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,code);return id;
 }
 static SalesCustomerDraft CustomerProposalDraft(AgentProposal p)
 {
  var draft=JsonSerializer.Deserialize<SalesCustomerDraft>(p.PayloadJson)!;
  // Existing pending proposals also retain the code already shown to the user.
  return string.IsNullOrWhiteSpace(draft.Input.Code)?draft with{Input=draft.Input with{Code=JsonSerializer.Deserialize<SalesCustomerPreview>(p.PreviewJson)!.Code}}:draft;
 }
}
