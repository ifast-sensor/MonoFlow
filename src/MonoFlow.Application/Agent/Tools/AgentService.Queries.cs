using System.Text.Json;
using System.Text.Json.Serialization;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 static readonly (string Plural,string Kind,string Label)[] DocumentKinds=[("quotations","quotation","报价"),("orders","order","订单"),("contracts","contract","合同"),("shipments","shipment","发货单")];
 static readonly JsonSerializerOptions QueryJson=new(ContextJson){DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull};
 static void AddDocumentTools(Actor a,List<AgentTool> tools)
 {
  const string search="""{"type":"object","additionalProperties":false,"properties":{"search":{"type":"string","maxLength":100,"description":"单号或客户名称；空字符串查最近记录"},"page":{"type":"integer","minimum":1,"maximum":100}},"required":["search","page"]}""";
  const string detail="""{"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","description":"逐字复制同类型 search 工具返回 items[].id 的完整 UUID；不是单号、客户ID、确认提案ID、其他类型单据ID或关联ID，不能自行拼写"}},"required":["id"]}""";
  foreach(var (plural,kind,label) in DocumentKinds)
   if(a.Has(kind+".view"))
   {
    var searchSchema=System.Text.Json.Nodes.JsonNode.Parse(search)!;
    if(kind is "order" or "contract"){
     var fields=searchSchema["properties"]!;
     if(kind=="contract")fields["search"]!["description"]="合同号、来源订单号、客户、标题或发票号码，空字符串查最近合同";
     fields["invoiceStatus"]=System.Text.Json.Nodes.JsonNode.Parse("""{"type":"string","enum":["all","none","partial","full","outstanding","unknown"],"description":"按登记筛选，unknown 待核实，outstanding 有余额。"}""");
     fields["collectionStatus"]=JsonSerializer.SerializeToNode(BusinessAgentQueries.CollectionFilter);
     if(kind=="contract"){fields["externalNumber"]=new System.Text.Json.Nodes.JsonObject{["type"]="string",["maxLength"]=100,["description"]="可选，客户外部合同编号精确匹配"};fields["orderId"]=new System.Text.Json.Nodes.JsonObject{["type"]="string",["description"]="可选，已查询订单的完整UUID"};fields["fileSha256"]=new System.Text.Json.Nodes.JsonObject{["type"]="string",["description"]="可选，上传原件的64位SHA256精确匹配，需要合同附件读取权"};}}
    if(kind=="shipment"){var fields=searchSchema["properties"]!;foreach(var key in new[]{"sourceKind","purpose","customerId","loanId","orderId"})fields[key]=JsonSerializer.SerializeToNode(new{type="string",description=key=="sourceKind"?"order / loan / direct；省略为全部":key=="purpose"?"sale / loan / sample / gift / repair / other；省略为全部":"可选，来源或客户 UUID"});}
    if(kind is "quotation" or "order"){
     var fields=searchSchema["properties"]!;
     fields["search"]!["description"]="单号、客户、产品、规格或业务描述；空字符串查最近记录";
     fields["status"]=JsonSerializer.SerializeToNode(new{type="string",description="单据状态",@enum=kind=="order"?new[]{"all","draft","confirmed","closed","cancelled"}:new[]{"all","draft","issued","accepted","declined","void"}});
     foreach(var name in new[]{"dateFrom","dateTo"})fields[name]=JsonSerializer.SerializeToNode(new{type="string",format="date",description="单据日期（含）"});
     foreach(var name in new[]{"minGross","maxGross"})fields[name]=JsonSerializer.SerializeToNode(new{type="number",minimum=0,description="含税总额"});
    }
    tools.Add(WithSearchView(new("search_"+plural,DocumentSearchDescription(kind,label),JsonSerializer.SerializeToElement(searchSchema)),"标识、单号、客户、日期、状态和版本"));
    var detailNode=System.Text.Json.Nodes.JsonNode.Parse(detail)!;
    if(kind is "quotation" or "contract")detailNode["properties"]!["revision"]=JsonSerializer.SerializeToNode(new{type=new[]{"integer","null"},minimum=1,description="可选：读取指定旧修订版本号；旧版本只读；要修改单据或更新状态，请省略 revision 并读取当前版本"});
    tools.Add(new("get_"+kind,"用于核对已定位"+label+"的当前明细、版本与状态。可使用已知的该类型 id；标识不明确时使用 search_"+plural+" 定位，不同类型标识不能混用。报价和合同可传 revision 读取旧修订正文，旧版本仅供查看，修改内容或更新状态须使用当前版本。返回授权字段、可用动作和各动作材料，以及有权查看的附件清单，未返回的金额不得猜测；只读，不修改状态。订单 settlement 含回款、开票及可用操作。prepare_receipt 或 prepare_invoice 可直接传 orderId，生效主合同自动承接；无合同也可登记。订单逐行列订购、有效已发和剩余量，待发货单不计已发；合同付款节点表示约定，当前合同 receipts 含实际回款、未收、逾期、分摊和流水，待核实不算欠款。当前合同 invoices 含已开票、剩余可开金额和发票记录，独立于回款和发货。协作与交接使用 get_document_collaboration，评论使用 list_document_comments，附件移除或回单证据关联使用 prepare_attachment_action，订单交付经办人与交付待办使用 get_order_delivery。",JsonSerializer.SerializeToElement(detailNode)));
   }
 }
 static string DocumentSearchDescription(string kind,string label)
 {
  var filters=kind switch
  {
   "order"=>"按 collectionStatus 筛回款、invoiceStatus 筛开票。",
   "quotation"=>"也支持产品、规格及业务描述的混合检索。状态、日期、金额须使用对应筛选参数，勿将语义相近当作满足这些条件。",
   "contract"=>"可用 search 按发票号码找合同（含已冲销记录），按 invoiceStatus 查开票，按 collectionStatus 查回款和逾期，按 externalNumber、orderId、fileSha256 定位。外部编号不同是冲突线索，客户、产品和金额相同不足以证明是同一合同。",
   _=>""
  };
  return $"查找{label}。个人查总数用 view=count、search 为空字符串、page=1，读取 total。群聊不提供总数，count 只返回可见摘要。"
   +$"每页10条。{filters}仅查授权范围，核对候选 id 后读取同类型详情。";
 }
 static bool IsDocumentTool(string name)=>DocumentKinds.Any(k=>name=="search_"+k.Plural||name=="get_"+k.Kind);
 static void Remember(AgentGuard guard,string kind,Guid id,string number,bool amounts)
 {
  var old=guard.Documents.SingleOrDefault(d=>d.Kind==kind&&d.Id==id);
  if(old is not null)guard.Documents.Remove(old);
  guard.Documents.Add(new(kind,id,number,amounts||(old?.Amounts??false)));
 }
 static object SalesSummary(SalesDocument d,bool order,bool allowAmounts=true)=>new{settlement=order&&allowAmounts&&d.Settlement is {} s?new{s.ContractId,s.Gross,s.Received,s.Outstanding,s.Overdue,s.Invoiced,s.Remaining,collectionStatus=s.Balance.Status,invoiceStatus=s.Invoices.Status}:null,d.Id,d.Number,d.Title,d.Version,d.CustomerName,d.OwnerName,d.Date,revision=order?(int?)null:d.Revision,d.Status,deliveryStatus=order?d.DeliveryStatus:null,amountVisible=allowAmounts&&d.Gross.HasValue,total=allowAmounts?d.Gross:null,currency=allowAmounts&&d.Gross.HasValue?d.Currency:null};
 static object ContractSummary(Contract c,bool allowAmounts=true)=>new{c.BusinessKind,c.Id,c.Number,externalNumber=allowAmounts?c.ExternalNumber:null,c.Version,c.CustomerName,c.OwnerName,c.Title,c.Date,c.Revision,c.Status,c.SignedDate,c.DirectArchive,c.IndependentDraft,amountVisible=allowAmounts&&c.Amount.HasValue,invoiceBalance=allowAmounts?c.Invoices:null,balance=allowAmounts?c.Balance:null,total=allowAmounts?c.Amount:null};
 static object ShipmentSummary(Shipment s)=>new{s.Id,s.Number,s.Version,s.SourceKind,s.Purpose,s.OrderId,s.OrderNumber,s.LoanId,s.LoanNumber,s.CustomerId,s.CustomerName,s.Date,s.Status,statusLabel=Shipment.StatusLabel(s.Status),s.PlannedDate,s.ShippedDate,s.ReceivedDate};
 // 编辑能力按状态给事实：草稿走 changes.lines 改成交，已确认只走 lineChanges 调整资料，其余状态只读。
static object OrderAdjustmentFacts(SalesDocument d,bool canAdjust){
 if(d.Status=="draft")return new{allowed=canAdjust,tool="prepare_order_update",mode="draft",fields=new[]{"title","contact","terms","discountReason","negotiatedGross","priceBasis","lines"},reasonRequired=false,scope="草稿订单可直接改成交内容：changes.lines 提交修改后的完整明细，可改数量、单价、折扣、税率和交期，新增行 id=null，遗漏的原行表示删除；同一型号可有多行，用 description、groupName 区分。手工价、行折扣、整单优惠或零价行须填写 changes.discountReason 并具备价格与调价权限。不能改客户、日期、负责人、编号或状态；保存后仍是草稿。收货资料和约定行交期用 prepare_order_delivery。"};
 if(d.Status=="confirmed")return new{allowed=canAdjust,tool="prepare_order_update",mode="confirmed",fields=new[]{"title","contact","lineChanges[].description","lineChanges[].groupName","lineChanges[].customSpecifications","lineChanges[].productId","lineChanges[].specificationId","lineOrder"},reasonRequired=true,scope="已确认订单只能调整资料：title、contact、lineChanges、lineOrder，reason 必填；不能用 changes.lines 改数量或价格。contact 修改本单商务联系人，不改客户档案、合同或收货人；普通定制补录范围以 lineAdjustments 为准；规格调整时相关待发货单随订单同步，涉及合同须核对原约定依据，定制仅补充无冲突的缺失属性。产品/SKU录入错误使用 recordingCorrection 所述模式，可纠正已履约行；保留数量、价格、复核及历史文件；交付资料用 prepare_order_delivery。"};
 return new{allowed=false,tool="prepare_order_update",mode=d.Status,fields=Array.Empty<string>(),reasonRequired=false,scope="当前订单不接受普通资料修改；录入纠正能力见 recordingCorrection，实际换货、退货或调整约定请使用对应的变更流程。"};
}
static object SalesDetails(SalesDocument d,bool order,IReadOnlyList<object>? files=null,bool canAdjust=false,object[]? lineAdjustments=null,object? settlement=null)=>new{settlement,lineAdjustments,summary=SalesSummary(d,order),adjustment=order?OrderAdjustmentFacts(d,canAdjust):null,d.PriceBasis,priceMeaning=d.Gross.HasValue?"unitPrice 为折扣前未税单价；grossUnitPrice 是录入的含税原价（可能为空），inclusiveUnitPrice 是展示用含税单价；gross 是优惠后的行含税金额。修改时含税原价优先，勿将两个价格同时传入。":null,contact=d.BusinessContact,d.RecipientContactId,d.ShippingAddressId,d.ValidUntil,d.Recipient,d.Phone,d.ShippingAddress,d.Terms,d.DiscountReason,d.NegotiatedGross,needsReview=d.Gross.HasValue?(bool?)d.NeedsReview:null,d.SourceQuotationId,d.OrderId,d.OrderDeleted,d.OriginalGross,d.Net,d.Tax,files,lines=d.Lines.Select(l=>new{l.Id,l.ProductId,l.Position,l.ProductCode,l.ProductName,l.Kind,l.Description,l.Brand,l.Manufacturer,l.GroupName,specification=LineSpecification.Read(l.SpecificationJson),l.Unit,l.Quantity,l.DeliveryDate,shippedQuantity=order?(decimal?)l.ShippedQuantity:null,serviceCompletedQuantity=order?(decimal?)l.ServiceCompletedQuantity:null,requiresShipment=l.RequiresShipment,remainingQuantity=order?(decimal?)l.RemainingQuantity:null,l.UnitPrice,l.GrossUnitPrice,l.InclusiveUnitPrice,l.DiscountPercent,l.TaxRate,l.Gross}),quantityMeaning=order?"已发为确认发货扣除误发冲正后的有效量；待发货单不占量。剩余量不代表已取消或已关闭订单仍可继续发货。不同单位的数量不可合计。":null};
 sealed record AgentFileView(Guid Id,string Name,string Category,string Description,long Size,string Sha256,bool Evidence,bool ContainsPrices){public Guid? ReplacedById{get;init;}public string? ReplacementName{get;init;}};
 // 附件清单只保留一份投影和 guard 登记，四种单据详情共用。
 static async Task<AgentFileView[]?> VisibleFiles(IWorkspace db,Guid company,AgentGuard guard,AttachmentTarget target,bool visible,bool amounts,long version)
 {
  if(!visible)return null;
  var files=(await db.AttachmentsAsync(company,target,amounts)).Where(f=>f.RemovedAt is null).Select(f=>new AgentFileView(f.Id,f.Name,f.Category,f.Description,f.Size,f.Sha256,f.Evidence,f.ContainsPrices){ReplacedById=f.ReplacedById,ReplacementName=f.ReplacementName}).ToArray();
  foreach(var f in files)guard.Attachments[f.Id]=version;
  return files;
 }
 static async Task<(string Text,bool Prepared)> QueryDocuments(IWorkspace db,Actor a,Guid conversation,AgentCall call,JsonElement args,AgentGuard guard,IReadOnlyList<Actor> audience,bool group,EmbeddingQuery? vector=null,bool persist=true,Actor? executor=null)
 {
  var search=call.Name.StartsWith("search_",StringComparison.Ordinal);var entry=DocumentKinds.Single(k=>call.Name==(search?"search_"+k.Plural:"get_"+k.Kind));var kind=entry.Kind;object result;
  if(search)
  {
   var view=ReadSearchView(args,group);
   if(kind=="contract")CheckOptional(args,["search","page"],"view","externalNumber","orderId","fileSha256","collectionStatus","invoiceStatus");else if(kind=="order")CheckOptional(args,["search","page"],"view","status","dateFrom","dateTo","minGross","maxGross","invoiceStatus","collectionStatus");else if(kind=="quotation")CheckOptional(args,["search","page"],"view","status","dateFrom","dateTo","minGross","maxGross");else CheckOptional(args,["search","page"],"view","sourceKind","purpose","customerId","loanId","orderId");var term=ReadText(args.GetProperty("search"),"$.search");Rules.Length(term,100);var page=ReadInteger(args.GetProperty("page"),"$.page");if(page is <1 or >100)throw new RuleViolation("页码应在 1～100 之间。");
   long total;var mode="keyword_only";var hasMore=false;IEnumerable<object> items;
   if(kind is "quotation" or "order")
   {
    var q=new SalesQuery{Search=term,Page=(int)page,PageSize=10,BusinessSearch=BusinessSearchService.Context(vector,audience)};
    if(args.TryGetProperty("status",out var status))q.Status=status.ValueKind==JsonValueKind.Null?"all":ReadText(status,"$.status");
    if(args.TryGetProperty("dateFrom",out var start))q.DateFrom=ReadDate(start,"$.dateFrom");
    if(args.TryGetProperty("dateTo",out var end))q.DateTo=ReadDate(end,"$.dateTo");
    if(args.TryGetProperty("minGross",out var min))q.MinGross=ReadNumber(min,"$.minGross");
    if(args.TryGetProperty("maxGross",out var max))q.MaxGross=ReadNumber(max,"$.maxGross");
    if(args.TryGetProperty("collectionStatus",out var collection))q.CollectionStatus=ReadText(collection,"$.collectionStatus");
    if(args.TryGetProperty("invoiceStatus",out var invoiceFilter))q.InvoiceStatus=ReadText(invoiceFilter,"$.invoiceStatus");
    q.Validate();var data=await db.SalesPageAsync(a,q,kind=="order");total=data.Total;mode=data.SearchMode;
    hasMore=(long)q.Page*q.PageSize<total;
    var visible=new List<object>();
    foreach(var d in data.Items){
     var access=group?(await SalesService.Load(db,a,d.Id,kind=="order",includeAmounts:false)).Access:d.Access;
     var authorization=ResourceAuthorization.For(kind,access);
     if(group&&!authorization.CanAll(audience))continue;
     var money=d.Gross.HasValue&&(!group||authorization.CanAll(audience,kind+".amount.read"));
     if(money&&d.Settlement?.ContractId is Guid linked){
      // The paged query already intersects order and contract scopes for every viewer.
      Remember(guard,"contract",linked,d.Settlement.ContractNumber,true);
     }
     if((q.CollectionStatus!="all"||q.InvoiceStatus!="all")&&(!money||d.Settlement is null))continue;
     Remember(guard,kind,d.Id,d.Number,money);
     if(view==SearchView.Summary)visible.Add(new{d.Id,d.Number,d.CustomerName,d.Date,d.Status,d.Version});
     else if(view==SearchView.Detail)visible.Add(SalesSummary(d,kind=="order",money));
    }
    items=visible;
   }
   else
   {
    var q=new BusinessListQuery{ReceiptAudience=audience,CollectionStatus=args.TryGetProperty("collectionStatus",out var state)?ReadText(state,"$.collectionStatus"):"all",Search=term,Page=(int)page,PageSize=10};
    if(kind=="contract"){
     if(args.TryGetProperty("invoiceStatus",out var invoiceStatus))q.InvoiceStatus=ReadText(invoiceStatus,"$.invoiceStatus");
     if(args.TryGetProperty("externalNumber",out var external))q.ExternalNumber=Rules.Required(ReadText(external,"$.externalNumber"),"外部合同编号",100);
     if(args.TryGetProperty("orderId",out var order)){q.OrderId=ReadReference(order,"$.orderId");if(!guard.Documents.Any(d=>d.Kind=="order"&&d.Id==q.OrderId))throw new ToolArgumentsException("$.orderId",expected:"已查询订单标识",actual:"来源未查询");}
     if(args.TryGetProperty("fileSha256",out var hash)){q.FileSha256=ReadText(hash,"$.fileSha256").ToUpperInvariant();if(!System.Text.RegularExpressions.Regex.IsMatch(q.FileSha256,"^[A-F0-9]{64}$"))throw new ToolArgumentsException("$.fileSha256");audience.RequireAll("contract.attachment.read");}
    }
    q.Validate();
    if(kind=="contract"){
     var data=await db.ContractPageAsync(a,q);
     total=data.Total;mode=string.IsNullOrWhiteSpace(term)?"browse":"keyword_only";hasMore=(long)q.Page*q.PageSize<total;
     var visible=new List<object>();
     foreach(var c in data.Items){
      var authorization=ResourceAuthorization.For(c);
      if(!authorization.CanAll(audience))continue;
      var money=authorization.CanAll(audience,"contract.amount.read");
      // 命中回款或开票筛选本身就透露款项状态，历史回读也必须核验金额权限。
      if((q.CollectionStatus!="all"||q.InvoiceStatus!="all")&&!money)continue;
      Remember(guard,kind,c.Id,c.Number,money);
      if(view==SearchView.Summary)visible.Add(new{c.Id,c.Number,c.CustomerName,c.Date,c.Status,c.Version});
      else if(view==SearchView.Detail)visible.Add(ContractSummary(c,money));
     }
     items=visible;
    }
    else{var sq=new ShipmentQuery{Search=term,Page=(int)page,PageSize=10};if(args.TryGetProperty("sourceKind",out var source))sq.SourceKind=ReadText(source,"$.sourceKind");if(args.TryGetProperty("purpose",out var purpose))sq.Purpose=ReadText(purpose,"$.purpose");if(args.TryGetProperty("customerId",out var customer))sq.CustomerId=ReadOptionalId(customer,"$.customerId");if(args.TryGetProperty("loanId",out var loan))sq.LoanId=ReadOptionalId(loan,"$.loanId");if(args.TryGetProperty("orderId",out var order))sq.OrderId=ReadOptionalId(order,"$.orderId");sq.Validate();var data=await db.ShipmentPageAsync(audience,sq);total=data.Total;mode=string.IsNullOrWhiteSpace(term)?"browse":"keyword_only";hasMore=sq.Page*sq.PageSize<total;foreach(var item in data.Items)Remember(guard,kind,item.Id,item.Number,false);items=view==SearchView.Summary
      ?data.Items.Select(s=>new{s.Id,s.Number,s.CustomerName,s.Date,s.Status,s.Version}):data.Items.Select(ShipmentSummary);
    }
   }
   result=view==SearchView.Count?BusinessAgentQueries.CountResult(kind,mode,total):new{kind,mode,total=group?(long?)null:total,page,pageSize=10,items,hasMoreCandidates=group?(bool?)null:hasMore,scope=group?"仅群成员共同可见结果，不提供请求人个人结果总数":"当前用户授权范围",observedAt=DateTime.UtcNow};
  }
  else
  {
   if(kind is "quotation" or "contract")CheckOptional(args,["id"],"revision");else CheckObject(args,"id");var id=ReadReference(args.GetProperty("id"),"$.id");int? revision=args.TryGetProperty("revision",out var revisionNode)&&revisionNode.ValueKind!=JsonValueKind.Null?(int)ReadInteger(revisionNode,"$.revision"):null;if(revision is <1)throw new ToolArgumentsException("$.revision",expected:"正整数修订版本号");object detail;
   if(kind is "quotation" or "order"){var d=await SalesService.Load(db,a,id,kind=="order",revision,false);var authorization=ResourceAuthorization.For(kind,d.Access);authorization.RequireAll(audience);if(authorization.CanAll(audience,kind+".amount.read"))d=await SalesService.Load(db,a,id,kind=="order",revision);Remember(guard,kind,id,d.Number,d.Gross.HasValue);if(kind=="order"&&revision is null)RememberCorrectionVersion(guard,kind,id,d.Version);if(revision is null&&d.Gross.HasValue)guard.CommercialEdits[kind+"/"+id]=d.Version;var fileVisible=authorization.CanAll(audience,kind+".attachment.read",kind+".amount.read");var files=await VisibleFiles(db,a.CompanyId,guard,new(kind,id,kind=="quotation"?d.VersionId:null),fileVisible,true,d.Version);var lineAdjustments=kind=="order"&&d.Status=="confirmed"?await SalesService.OrderAdjustmentCapabilities(db,executor??a,audience,d):null;detail=SalesDetails(d,kind=="order",files,kind=="order"&&authorization.Can(executor??a,"order.write","order.amount.read")&&authorization.CanAll(audience,"order.amount.read")&&audience.All(v=>v.Has("customer.view")&&v.Has("product.view")),lineAdjustments,kind=="order"?await OrderSettlementDetails(db,a,executor??a,audience,guard,d,fileVisible):null);if(kind=="order"){guard.ShipmentSources.Add(id);guard.MasterEdits["shipment_order/"+id]=d.Version;if(d.Gross.HasValue)guard.ContractSources.Add(id);}}
   else if(kind=="contract"){var c=await ContractService.Load(db,a,id,revision,includeAmounts:false);var authorization=ResourceAuthorization.For(c);authorization.RequireAll(audience);if(authorization.CanAll(audience,"contract.amount.read"))c=await ContractService.Load(db,a,id,revision);Remember(guard,kind,id,c.Number,authorization.CanAll(audience,"contract.amount.read"));if(revision is null)RememberCorrectionVersion(guard,kind,id,c.Version);if(revision is null&&authorization.CanAll(audience,"contract.amount.read"))guard.ContractEdits[id]=c.Version;var files=await VisibleFiles(db,a.CompanyId,guard,new("contract",c.Id,c.VersionId),authorization.CanAll(audience,"contract.amount.read","contract.attachment.read"),true,c.Version);
    var showLedgers=revision is null&&authorization.CanAll(audience,"contract.amount.read")&&!audience.Any(x=>x.IsCustomer);
    var showEvidence=authorization.CanAll(audience,"contract.attachment.read");
    var receipts=showLedgers?await ContractReceiptService.Ledger(db,a,c,showEvidence):null;
    var invoices=showLedgers?await ContractInvoiceService.Ledger(db,a,c,showEvidence):null;
    detail=new{summary=ContractSummary(c),
     settlementActions=showLedgers&&(receipts!=null||invoices!=null)?SettlementActions(executor??a,authorization,receipts?.Balance,invoices?.Balance):null,
     invoices,receipts,
     c.OrderStatus,c.DraftOrderSource,orderLinesChanged=authorization.CanAll(audience,"contract.amount.read")?(bool?)c.OrderLinesChanged:null,c.DirectArchive,archiveMeaning=c.DirectArchive?"历史合同归档；可按原件补录标的，未生成订单、批准或签署事实。":null,titleCorrection=new{allowed=revision is null&&c.TitleEditable&&authorization.Can(executor??a,"contract.write","contract.amount.read")&&authorization.CanAll(audience,"contract.amount.read"),tool="prepare_contract_update",fields=new[]{"title"},bodyReviewRequired=c.BodyTitleNeedsReview,meaning="签署前可微调业务标题，不改变流程阶段；已选生成正文标题不一致时须重新生成并选用，历史批准文件保持不变。"},contactCorrection=new{allowed=revision is null&&c.Status=="approved"&&authorization.Can(executor??a,"contract.write","contract.amount.read")&&authorization.CanAll(audience,"contract.amount.read"),tool="prepare_contract_update",fields=new[]{"contact"},meaning="仅更正商务联络资料，保留批准正文、历史输出和签署人；不需要退回合同。"},signingParty=authorization.CanAll(audience,"contract.amount.read")?new{c.SigningPartyId,profile=c.SigningParty}:null,contact=c.BusinessContact,c.CounterpartySigner,c.CounterpartySignerTitle,c.ExternalNumber,c.EffectiveFrom,c.EffectiveTo,c.Terms,files,payments=c.Amount.HasValue?c.Payments:null,paymentMeaning="付款节点仅为合同约定，不表示实际收款。",lines=c.Lines.Select(l=>new{l.Id,l.ProductId,l.SourceLineId,l.Position,l.ProductCode,l.ProductName,l.Kind,l.Description,l.Brand,l.Manufacturer,l.GroupName,specification=LineSpecification.Read(l.SpecificationJson),l.Unit,l.Quantity,l.UnitPrice,l.GrossUnitPrice,l.DiscountPercent,l.TaxRate,l.Gross,l.PriceSource})};}
   else{var s=await ShipmentService.Load(db,a,id);var authorization=ResourceAuthorization.For(s);authorization.RequireAll(audience);guard.ShipmentEdits[id]=s.Version;RememberCorrectionVersion(guard,kind,id,s.Version);Remember(guard,kind,id,s.Number,false);var fileVisible=authorization.CanAll(audience,"shipment.attachment.read");var fileAmounts=s.OrderId is not null&&authorization.CanAll(audience,"order.amount.read");var files=await VisibleFiles(db,a.CompanyId,guard,new("shipment",id),fileVisible,fileAmounts,s.Version);detail=new{summary=ShipmentSummary(s),s.OriginalSourceKind,s.OverageReason,s.OverageApprovedVersion,s.AdvanceApproved,s.AdvanceReason,s.AdvanceApprovedBy,s.AdvanceApprovedAt,followUpTool="prepare_shipment_follow_up",collaboration=s.OrderId is null?null:new{kind="order",id=s.OrderId,readTool="get_order_delivery",scope="请在来源订单上调整交付经办人或分配交付任务。"},returnThrough=s.LoanId is null?"shipment":"loan",s.RecipientContactId,s.ShippingAddressId,s.Recipient,s.Phone,s.Address,s.AddressReason,s.Carrier,s.TrackingNo,files,lines=s.Lines.Select(l=>new{l.Id,l.OrderId,l.OrderNumber,l.ProductId,l.SpecificationId,l.LoanItemId,serials=l.Serials.Select(x=>x.Serial),l.OrderItemId,l.Position,l.ProductCode,l.ProductName,l.Brand,l.Manufacturer,l.GroupName,specification=LineSpecification.Read(l.SpecificationJson),l.Unit,l.Quantity,l.Corrected,effectiveShippedQuantity=s.Status is "posted" or "received"?l.Effective:0}),quantityMeaning="待发货和已取消发货单不计实际已发；有效已发扣除误确认冲正。",sourceOrderLookup=s.OrderId is null?null:new{tool="search_orders",arguments=new{search=s.Lines.FirstOrDefault(l=>l.OrderId==s.OrderId)?.OrderNumber??s.OrderNumber,page=1},then="可用 orderId 调用 get_order 读取来源订单的当前逐行剩余量。"}};}
   var workflow=await DocumentFlowService.ViewWithinAsync(db,a,new(kind,id));
   var flowSubject=await DocumentFlowService.SubjectAsync(db,a,new(kind,id));
   var visibleActions=revision is not null?[]:kind=="shipment"||flowSubject.Authorization.CanAll(audience,kind+".amount.read")?workflow.Actions:[];
   var actionMaterials=new List<object>();
   foreach(var action in (revision is not null?Array.Empty<DocumentFlowAvailableAction>():visibleActions).Where(t=>t.RequiredFields.Contains("quantities")||t.RequiredFields.Contains("fileId")||kind=="contract"&&t.Code=="approve"))
   {
    var needsFile=action.RequiredFields.Contains("fileId")||kind=="contract"&&action.Code=="approve";
    if(needsFile&&!flowSubject.Authorization.CanAll(audience,kind+".attachment.read"))continue;
    var materials=await DocumentActionService.MaterialsWithinAsync(db,a,workflow.Target,action.Key);
    actionMaterials.Add(new{action.Key,files=materials.Files.Select(f=>new{f.Id,f.Name,f.Category,f.Sha256,f.Evidence}),lines=materials.Lines});
   }
   result=new{kind,detail,actionMaterials,recordingCorrection=revision is null&&DocumentCorrectionService.Supports(kind,flowSubject.Status)?new{tool="prepare_"+kind+"_update",correction=true,requiresReason=true,requiresUserConfirmation=true,requiredPermission=DocumentCorrectionService.Permission(kind),scope="纠正业务日期、产品/SKU及明细录入；数量、金额须校验既有履约和付款计划。关联单据一起预览，逐张检查独立纠正权限及金额权限，人工确认；保留系统单据编号、原件和历史版本。"}:null,workflow=new{workflow.Definition.Id,workflow.Definition.Revision,instanceVersion=workflow.Instance.Version,currentStage=workflow.Definition.StageLabel(workflow.Definition.Stages.Single(s=>s.Key==workflow.Instance.Stage))},availableActions=visibleActions.Select(t=>new{t.Key,t.Code,t.Label,t.FromLabel,t.ToLabel,t.Effect,t.RequiredFields,t.Suggested}),observedAt=DateTime.UtcNow};
  }
  // Persist the provenance before any model sees business data; history and completion recheck it.
  if(persist)await db.UpdateAgentGuardAsync(a,conversation,guard);
  return(JsonSerializer.Serialize(result,QueryJson),false);
 }
}
