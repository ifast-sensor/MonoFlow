using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddMaintenanceTools(Actor a,List<AgentTool> tools)
 {
  AddSpecificationTools(a,tools);
  static JsonElement Schema(object properties,string[] required)=>JsonSerializer.SerializeToElement(new{type="object",additionalProperties=false,properties,required});
  var customerId=ReferenceToolField("客户 UUID：search_customers/list_customers 或 get_customer 返回的 id，不是联系人或地址 id。");var productId=ProductIdField();var text=new{type="string"};var flag=new{type="boolean"};
  if(a.Has("customer.view")){
   tools.Add(new("list_customers","浏览当前授权客户。空查询词表示全部；按启用状态分页，total 为当前授权范围真实总数。群聊仅返回共同可见结果，不透露个人范围总数。",Schema(new{search=text,status=new{type="string",@enum=new[]{"all","active","inactive"}},page=new{type="integer",minimum=1,maximum=100}},["search","status","page"])));
   tools.Add(new("get_customer","读取已搜索或列出的客户完整资料、联系人、地址、状态、版本和可见合同回款汇总。按真实 id 定位；维护前先读取详情，不猜标识。",Schema(new{id=customerId},["id"])));
  }
  object Rows(object properties)=>new{type="array",maxItems=50,items=new{type="object",additionalProperties=false,properties=new{id=new{type=new[]{"string","null"},description="已有明细使用详情返回的 UUID；新增填 null"},@new=flag,changes=new{type="object",additionalProperties=false,minProperties=1,properties}},required=new[]{"id","new","changes"}}};
  if(a.Has("customer.view")&&a.Has("customer.write"))tools.Add(new("prepare_customer_update","准备客户资料变更核对卡。先 get_customer 读取当前资料；changes 只填用户要求变更的字段，例如 {\"id\":\"客户UUID\",\"changes\":{\"accountName\":\"账户名称\",\"bankName\":\"开户行\"}}；accountName 等资料不能放在顶层，清空文本填空字符串。contacts/addresses 是逐项新增或修改，未提及的联系人和地址保留；停用某项用 active=false，并同时取消原主联系人或默认地址标记。系统没有物理删除接口，不要承诺彻底删除联系人、地址或历史记录。设为主联系人/默认地址时需明确取消原有默认项。负责人和协作人变更使用 prepare_sharing，本工具不改协作范围。",Schema(new{id=customerId,changes=new{type="object",additionalProperties=false,minProperties=1,properties=new{code=text,name=text,shortName=text,customerType=text,taxNo=text,paymentTerms=text,accountName=BankToolField("accountName"),bankName=BankToolField("bankName"),bankAccount=BankToolField("bankAccount"),bankCode=BankToolField("bankCode"),active=flag,contacts=Rows(new{name=text,jobTitle=text,phone=text,email=text,primary=flag,active=flag}),addresses=Rows(new{label=text,line=text,country=text,province=text,city=text,district=text,postalCode=text,recipient=text,phone=text,defaultShipping=flag,defaultBilling=flag,active=flag})}}},["id","changes"])));
  if(a.Has("product.view")&&a.Has("product.write")){
   tools.Add(new("prepare_product_update","准备已有型号资料变更核对卡，先 get_product 或 get_products。changes 只填明确变更；未提及字段保留。分类标识来自 list_product_categories；参数已有值时不能换分类。成交价调整使用订单工具，SKU 通用价目使用 prepare_sku_prices。",Schema(new{id=productId,changes=new{type="object",additionalProperties=false,minProperties=1,properties=new{kind=ProductKindField(),code=text,name=text,categoryId=ReferenceToolField("list_product_categories 返回的分类 id，不是参数定义 id。"),tags=new{type="array",maxItems=ProductTags.MaxCount,items=new{type="string",maxLength=ProductTags.MaxLength},description="可选标签的完整列表；空数组清空标签，省略保留原值"},unit=new{type="string",@enum=ProductUnits.All},brandId=ProductBrandField(),description=text,active=flag,fulfillmentBlocked=flag}}},["id","changes"])));
   tools.Add(new("prepare_product_parameters","准备已有型号技术参数变更卡。先 get_product 或 get_products 获取 definitionId、类型、单位及当前值；values 仅列变更参数，未提及参数保留。空值明确清空，必填参数不能清空。不能新增不存在的参数定义或猜单位。这是型号共用参数；不同 SKU 值不同的属性不能用单个 SKU 的值填到型号上，也不能从附件配件参数推测主机参数；先核对定义适用范围。",Schema(new{id=productId,values=new{type="array",minItems=1,maxItems=100,items=new{type="object",additionalProperties=false,properties=new{definitionId=ReferenceToolField("型号详情 parameters[].definitionId，对应该型号分类的参数定义。"),numberValue=new{type=new[]{"number","null"}},textValue=new{type=new[]{"string","null"}},boolValue=new{type=new[]{"boolean","null"}}},required=new[]{"definitionId","numberValue","textValue","boolValue"}}}},["id","values"])));
  }
  if(a.Has("product.view")&&a.Has("product.delete"))tools.Add(new("prepare_sku_delete","准备删除非默认销售 SKU 的确认卡。先 get_product 或 get_products 读取当前型号与规格，id 使用型号标识，specificationId 使用详情返回的真实 SKU 标识。不删除型号；默认 SKU 不可删除，需先明确选择另一启用 SKU 为默认。删除后新单不能选用此 SKU，已有报价、订单、合同与发货保留原规格和价格快照并继续流转。停用使用 prepare_product_specifications 的 active=false。可用于 prepare_operations，用户确认后才保存。",Schema(new{id=productId,specificationId=SkuIdField()},["id","specificationId"])));
  if(a.Has("product.view")&&a.Has("product.price.read")&&a.Has("product.price.write"))tools.Add(new("prepare_sku_prices","准备指定 SKU 的阶梯价变更卡，支持含税原价和明确税率。id 填所属产品（型号）的 id，specificationId 填该产品下的 SKU id。先 get_product 或 get_products 读取当前 SKU 和价格。tiers 是用户明确核对的完整价目，minimum 为递增正数（最多两位小数），首档可从任意正数（最多两位小数）开始。每档可填 maximum 数量上限，低于首档或超范围需询价；specificationId 必须使用详情返回的真实 SKU 标识；默认规格也是一个 SKU。固定价只需一档，空数组清除价目。含税价格直接填写 grossUnitPrice + taxRate，并将 unitPrice 设为 null；未税价用 unitPrice。系统负责换算，运费口径须明确。合同成交价只写订单，不能自动推广成通用价目。",Schema(new{id=productId,specificationId=SkuIdField(),tiers=PriceTiersSchema()},["id","specificationId","tiers"])));
 }
 static async Task<(string Text,bool Prepared)> QueryCustomers(IWorkspace db,Actor requester,IReadOnlyList<Actor> audience,AgentConversation c,string tool,JsonElement args,AgentGuard guard,bool persist=true)
 {
  audience.RequireAll("customer.view");object result;
  if(tool=="list_customers"){
   CheckObject(args,"search","status","page");var q=new CustomerQuery{Search=ReadText(args.GetProperty("search"),"$.search"),Status=ReadText(args.GetProperty("status"),"$.status"),Page=args.GetProperty("page").GetInt32(),PageSize=20};q.Validate();var page=await db.CustomerPageAsync(requester,q);var visible=new List<Customer>();
   foreach(var item in page.Items){var customer=(await db.CustomerAsync(requester.CompanyId,item.Id))!;if(audience.All(v=>ResourceAuthorization.For("customer",customer.Access).Can(v,"customer.view")))visible.Add(customer);}
   foreach(var customer in visible){guard.Customers.Add(customer.Id);}
   result=new{total=c.Kind=="group"?(long?)null:page.Total,page.Page,page.PageSize,hasMore=c.Kind=="group"?(bool?)null:(long)page.Page*page.PageSize<page.Total,items=visible.Select(v=>new{v.Id,v.Code,v.Name,v.Active,v.Version})};
  }else{
   CheckObject(args,"id");var id=ReadReference(args.GetProperty("id"),"$.id");if(!guard.Customers.Contains(id))throw ReferenceError("$.id",id,guard.Customers.Select(c=>new{id=c}).ToArray());
   var customer=await db.CustomerAsync(requester.CompanyId,id)??throw new RuleViolation("客户不存在。");ResourceAuthorization.For("customer",customer.Access).RequireAll(audience);guard.MasterEdits["customer/"+id]=customer.Version;
   var receipts=(await db.CustomerReceiptsAsync(requester,audience,[id])).GetValueOrDefault(id);
   if(receipts is not null)guard.ReceiptContracts.UnionWith(receipts.ContractIds);
   result=new{receipts,customer.Id,customer.Code,customer.Name,customer.ShortName,customer.CustomerType,customer.TaxNo,customer.PaymentTerms,customer.AccountName,customer.BankName,customer.BankAccount,customer.BankCode,customer.Active,customer.Version,customer.Contacts,customer.Addresses};
  }
  if(persist)await db.UpdateAgentGuardAsync(requester,c.Id,guard);return(JsonSerializer.Serialize(result,ContextJson),false);
 }
 static async Task<(string Text,bool Prepared)> PrepareMaintenance(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,string tool,JsonElement args,AgentGuard guard)
 {
  var kind=tool=="prepare_customer_update"?"customer":"product";var operation=tool switch{"prepare_sku_delete"=>"specification_delete","prepare_sku_prices"=>"prices","prepare_product_parameters"=>"parameters","prepare_product_specifications"=>"specifications",_=>"update"};var field=operation=="prices"?"tiers":operation=="parameters"?"values":operation=="specifications"?"specifications":"changes";
  if(operation is "prices" or "specification_delete")CheckObject(args,operation=="specification_delete"?new[]{"id","specificationId"}:new[]{"id",field,"specificationId"});else CheckObject(args,"id",field);var id=ReadReference(args.GetProperty("id"),"$.id");var version=ObservedVersion(guard,kind,id);
  JsonNode changes;
  if(operation=="specification_delete"){
   var selected=ReadReference(args.GetProperty("specificationId"),"$.specificationId");changes=JsonSerializer.SerializeToNode(new SpecificationDeletion(selected,ObservedSpecificationVersion(guard,id,selected)),ContextJson)!;
  }else changes=JsonNode.Parse(args.GetProperty(field).GetRawText())!;
  if(operation=="specifications")changes=await NormalizeSpecifications(db,executor,changes,id,guard);
  if(operation=="prices"){var selected=ReadReference(args.GetProperty("specificationId"),"$.specificationId");var sku=(await db.ProductSpecificationsAsync(executor.CompanyId,id,true)).SingleOrDefault(s=>s.Id==selected)??throw new RuleViolation("标准规格不存在。");var observed=ObservedSpecificationVersion(guard,id,sku.Id);changes=JsonSerializer.SerializeToNode(new SpecificationPriceChange(sku.Id,observed,ReadPriceTiers(JsonSerializer.SerializeToElement(changes),"$.tiers",(await db.ProductAsync(executor.CompanyId,id,false))!.Kind)),ContextJson)!;}
  if(kind=="customer")foreach(var name in new[]{"contacts","addresses"})if(changes[name] is JsonArray rows)for(var index=0;index<rows.Count;index++)
  {
   // Rows arrive from the model: report the field path instead of letting a node cast fail into a generic receipt.
   var path="$."+field+"."+name+"["+index+"]";
   if(rows[index] is not JsonObject item)throw ArgumentError(path,"包含 id、new、changes 的"+(name=="contacts"?"联系人":"地址")+"对象",JsonSerializer.SerializeToElement(rows[index]));
   if(ReadBoolean(JsonSerializer.SerializeToElement(item["new"]),path+".new")){if(item["id"] is not null)throw new RuleViolation("新增明细的 id 请填 null，由系统生成。");item["id"]=Guid.NewGuid();}
  }
  var input=new AgentMaintenanceInput(id,version,JsonSerializer.SerializeToElement(changes));var preview=await AgentMaintenanceService.Prepare(db,executor,kind,operation,input);
  foreach(var viewer in audience)await ReadMaintenance(db,viewer,kind,operation,input.Id);
  await AddModuleProposal(db,requester,executor,conversation,running,kind,operation,input,preview);return("资料变更已准备，等待核对确认。",true);
 }
 static async Task ReadMaintenance(IWorkspace db,Actor viewer,string kind,string operation,Guid id)
 {
  if(kind=="customer"){var c=await db.CustomerAsync(viewer.CompanyId,id)??throw new RuleViolation("客户不存在。");ResourceAuthorization.For("customer",c.Access).Require(viewer,"customer.view");}
  else{viewer.Require("product.view");if(operation is "prices" or "specifications")viewer.Require("product.price.read");if(await db.ProductAsync(viewer.CompanyId,id,false) is null)throw new RuleViolation("型号不存在。");}
 }
 static async Task AddModuleProposal(IWorkspace db,Actor requester,Actor executor,Guid conversation,AgentTurn turn,string kind,string operation,object input,object preview)
 {
  var payload=JsonSerializer.Serialize(input,input.GetType());var json=JsonSerializer.Serialize(preview,preview.GetType());await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=turn.ContextRevision,AudienceStamp=turn.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=json,Hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=json})});
 }
 static async Task<Guid> ConfirmMaintenance(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentMaintenanceInput>(p.PayloadJson)!;var preview=await AgentMaintenanceService.Prepare(db,a,p.Kind,p.Operation,input);if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;var id=await AgentMaintenanceService.Save(db,a,p.Kind,p.Operation,input);if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Name);return id;
 }
 static async Task<bool> ModulePreviewMatches(IWorkspace db,Actor a,AgentProposal p,object preview,bool record)
 {
  var now=Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview,preview.GetType())});if(now==p.Hash)return true;if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return false;
 }
}
