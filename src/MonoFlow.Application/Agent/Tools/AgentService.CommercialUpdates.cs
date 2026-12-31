using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddCommercialUpdateTools(Actor a,List<AgentTool> tools)
 {
  const string schema="""
  {"type":"object","additionalProperties":false,"properties":{"documentId":{"type":"string","description":"逐字复制对应详情返回的完整 UUID，不是显示单号，不得自行生成或改写"},"changes":{"type":"object","minProperties":1,"additionalProperties":false,"properties":{"validUntil":{"type":"string","description":"仅报价可修改，yyyy-MM-dd"},"title":{"type":"string","maxLength":120,"description":"业务标题（title），说明这单是什么，客户侧项目名或设备/产线名称；空字符串清空；用户未说明时不要改"},"terms":{"type":"string","description":"用户明确约定的条款；空字符串清空"},"discountReason":{"type":"string","description":"价格调整说明：手工价、行折扣、整单优惠或零价行导致价格复核时必填"},"negotiatedGross":{"type":["number","null"],"description":"整单最终含税总额；null 取消整单优惠"},"lines":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"object","additionalProperties":false,"properties":{"id":{"type":["string","null"],"description":"已有行用原ID且保留productId；新增行为null"},"productId":{"type":"string","description":"原行保留 get 返回的 productId；新增型号使用 search_products 返回的 id"},"quantity":{"type":"number","minimum":0.01,"description":"本行最终数量，不是增减量；人天/小时支持两位小数，其他单位为整数"},"unitPrice":{"type":"number"},"discountPercent":{"type":"number","minimum":0,"maximum":100},"taxRate":{"type":"number","description":"来源明确的税率百分比；保留时用原值"},"deliveryDate":{"type":["string","null"],"description":"可选，yyyy-MM-dd；省略时原行保留交期、新行留空；JSON null 明确清空。原交期为空或新行未约定时直接留空，不为此追问"}},"required":["id","productId","quantity","unitPrice","discountPercent","taxRate"]},"description":"仅草稿：修改后完整明细列表，可增行、删行、改量、改价；只删除用户要求删除的行，未要求删除的原行必须保留。已确认订单改用 lineChanges。"}},"description":"仅提供用户要求修改的字段；省略保留原值，不提交整张对象"}},"required":["documentId","changes"]}
  """;
  foreach(var kind in new[]{"quotation","order"})if(kind=="order"?CanOfferDocumentUpdate(a,"order"):a.Has("customer.view")&&a.Has("product.view")&&new[]{".view",".write",".amount.read"}.All(s=>a.Has(kind+s)))
  {
   var scope=kind=="order"?"修改订单，或纠正单据日期及产品、数量、价格的录入错误。先 get_order 读取详情、明细及 adjustment；顶层传 documentId、changes，reason/basis 也在顶层。draft 修改草稿字段，无需 reason。普通模式 confirmed 只可改 title、contact、lineChanges、lineOrder，reason 必填；不改数量、价格；保留复核结果，不重算金额。普通资料调整仅可补录未履约、未终止行的 customSpecifications，相关待发货单同步规格；产品/SKU录入纠正用下述 correction 模式。关联合同的规格调整须提供 basis 并人工核对，仅补原约定缺失属性。closed 仅可录入纠正，cancelled 只读。收货资料、采购单号及约定交期用 prepare_order_delivery。":"先 get_quotation 读取当前详情，仅修改草稿；已发布报价不可改。";
   var draft="changes 省略字段保留。草稿 lines 提交修改后的完整列表，遗漏表示删除，保留未要求删除的行；同型号多行用 description/groupName 区分。数量变化沿用约定价格，仅明确要求时重算阶梯价。调价须有依据及权限；草稿修改清除旧优惠复核，仍有优惠须重新复核。普通模式不发布、不确认，不改客户、日期、负责人、编号或状态。"+(kind=="order"?"报价来源关系保留。":"有效期用 validUntil，行交期用 lines[].deliveryDate。");
   tools.Add(new("prepare_"+kind+"_update",scope+draft+(kind=="order"?DocumentCorrectionHelp:""),CommercialUpdateSchema(schema,kind)));
  }
 }
 static JsonElement CommercialUpdateSchema(string schema,string kind)
 {
  var node=JsonNode.Parse(schema)!;
  AddCommercialLineSchema(node["properties"]!["changes"]!["properties"]!["lines"]!["items"]!["properties"]!);
  var properties=node["properties"]!["changes"]!["properties"]!;
  properties["priceBasis"]=CommercialPriceBasisSchema();
  AddCommercialAdjustmentSchema(properties,false);
  AddCommercialPriceSchema(properties["lines"]!["items"]!["properties"]!,false);
  if(kind=="order")
  {
   properties.AsObject().Remove("validUntil");
   node["properties"]!["documentId"]!["description"]+="；不是 orderId，订单收货资料才用 prepare_order_delivery 的 orderId";
   properties["title"]!["description"]+=" 已确认订单也可微调标题，填写 reason；不改合同标题或历史打印文件。";
   node["properties"]!["reason"]=JsonNode.Parse("""{"type":"string","minLength":1,"maxLength":1000,"description":"仅已确认订单资料调整必填；说明用户要求的变更原因；草稿修改省略"}""");
   node["properties"]!["basis"]=JsonNode.Parse("""{"type":"string","minLength":1,"maxLength":2000,"description":"关联合同的规格纠正或定制补录必填：说明已约定事实的原件位置或用户确认依据，不用于变更原约定；其他资料调整省略"}""");
   properties["lineChanges"]=JsonNode.Parse("""{"type":"array","minItems":1,"maxItems":100,"description":"仅已确认订单：只列需要改的行，未列出的行和字段保留；不改金额、数量；SKU 纠正须先查询目标规格","items":{"type":"object","additionalProperties":false,"properties":{"lineId":{"type":"string","format":"uuid"},"description":{"type":"string","maxLength":2000},"groupName":{"type":"string","maxLength":80},"productId":{"type":"string","format":"uuid","description":"SKU 纠正的目标型号；省略保留原型号。跨型号必须同时填写 specificationId。"},"specificationId":{"type":"string","format":"uuid","description":"已查询的目标 SKU；原定制项保留并在确认卡核对，需改时显式提交 customSpecifications。"}},"required":["lineId"]}}""");
   properties["lineChanges"]!["items"]!["properties"]!["customSpecifications"]=properties["lines"]!["items"]!["properties"]!["customSpecifications"]!.DeepClone();
   properties["lineChanges"]!["items"]!["properties"]!["customSpecifications"]!["description"]+=" 提供时提交本行最终完整定制属性列表，保留未要求修改的既有定制项；省略字段才保留整组。";
   properties["lineOrder"]=JsonNode.Parse("""{"type":"array","minItems":1,"maxItems":100,"uniqueItems":true,"items":{"type":"string","format":"uuid"},"description":"仅已确认订单：需要调整显示顺序时，列出所有现有明细行 ID，不能增删行；不调整顺序则省略"}""");
  }
  if(kind=="order")AddDocumentCorrectionSchema(node,kind);
  return JsonSerializer.SerializeToElement(node);
 }
 static async Task CheckCommercialUpdateProposal(IWorkspace db,Actor viewer,AgentProposal p)
 {
  var draft=p.Kind=="quotation"?(CommercialDraft)JsonSerializer.Deserialize<QuoteDraft>(p.PayloadJson)!:JsonSerializer.Deserialize<OrderDraft>(p.PayloadJson)!;
  var target=await SalesService.Load(db,viewer,draft.Id,p.Kind=="order",includeAmounts:false);viewer.Require(p.Kind+".amount.read",target.Access);
  await CheckAdjustmentAudience(db,[viewer],JsonSerializer.Deserialize<CommercialUpdatePreview>(p.PreviewJson)!);
 }
 static async Task CheckAdjustmentAudience(IWorkspace db,IReadOnlyList<Actor> audience,CommercialUpdatePreview preview)
 {
  foreach(var viewer in audience){foreach(var shipment in preview.RelatedShipments??[])await ShipmentService.Load(db,viewer,shipment.Id);foreach(var id in (preview.RelatedContracts??[]).Select(c=>c.Id).Distinct())await ContractService.Load(db,viewer,id,includeAmounts:false);}
 }
 static async Task<(string Text,bool Prepared)> PrepareCommercialUpdate(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard,string kind)
 {
  if(kind=="order"&&CorrectionRequested(args))return await PrepareDocumentCorrection(db,requester,executor,audience,conversation,turn,running,args,guard,kind,"documentId");
  if(kind=="order")CheckOptional(args,["documentId","changes"],"reason","basis","correction");else CheckObject(args,"documentId","changes");var id=ReadReference(args.GetProperty("documentId"),"$.documentId");var version=ObservedVersion(guard,kind,id);
  var old=await SalesService.Load(db,executor,id,kind=="order");ResourceAuthorization.For(kind,old.Access).RequireAll(audience,kind+".amount.read");audience.RequireAll("product.view");BusinessExecutor.Version(old.Version,version);
  var customer=await db.CustomerAsync(executor.CompanyId,old.CustomerId)??throw new RuleViolation("客户不存在。");ResourceAuthorization.For("customer",customer.Access).RequireAll(audience);
  var draft=SalesService.Draft(old,kind);var original=SalesService.Draft(old,kind);var changes=args.GetProperty("changes");if(changes.ValueKind!=JsonValueKind.Object)throw new RuleViolation("商业草稿修改字段无效。");var keys=changes.EnumerateObject().Select(p=>p.Name).ToArray();string[] allowed=kind=="quotation"?["validUntil","title","terms","discountReason","negotiatedGross","lines","contact","priceBasis"]:["title","terms","discountReason","negotiatedGross","lines","contact","priceBasis"];
  if(kind=="order"&&old.Status=="confirmed"&&changes.TryGetProperty("lineChanges",out var correctionRows)&&correctionRows.ValueKind==JsonValueKind.Array&&correctionRows.EnumerateArray().Any(l=>l.ValueKind==JsonValueKind.Object&&(l.TryGetProperty("productId",out _)||l.TryGetProperty("specificationId",out _))))
   throw new RuleViolation("产品或 SKU 录入纠正请使用 correction=true，并填写 reason（basis 可选），以统一核对全部关联单据。");
  if(kind=="order"&&old.Status=="confirmed"){ApplyOrderAdjustmentChanges((OrderDraft)draft,changes,args,guard);await ContactAudience(db,executor,audience,old.CustomerId,draft.Contact);}
  else{
  if(keys.Length==0||keys.Distinct().Count()!=keys.Length||keys.Any(k=>!allowed.Contains(k)))throw new RuleViolation("请只提交允许修改的商业草稿字段，且不能重复。");
  foreach(var change in changes.EnumerateObject())switch(change.Name)
  {
   case "contact":draft.Contact=ReadContact(changes);await ContactAudience(db,executor,audience,old.CustomerId,draft.Contact);break;
   case "validUntil":((QuoteDraft)draft).ValidUntil=ReadDate(change.Value,"$.changes.validUntil");break;
   case "priceBasis":draft.PriceBasis=ReadText(change.Value,"$.changes.priceBasis");break;
   case "title":draft.Title=ReadText(change.Value,"$.changes.title");break;
   case "terms":draft.Terms=ReadText(change.Value,"$.changes.terms");break;
   case "discountReason":draft.DiscountReason=ReadText(change.Value,"$.changes.discountReason");break;
   case "negotiatedGross":draft.NegotiatedGross=change.Value.ValueKind==JsonValueKind.Null?(decimal?)null:ReadNumber(change.Value,"$.changes.negotiatedGross");break;
   case "lines":
    if(change.Value.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.changes.lines","明细数组，例如 [{...}]",change.Value);
    var lines=new List<AgentCommercialInputLine>();var linePosition=0;
    foreach(var line in change.Value.EnumerateArray())
    {
     var linePath=$"$.changes.lines[{linePosition++}]";CheckOptional(line,["id","productId","quantity","unitPrice","discountPercent","taxRate"],"deliveryDate","specificationId","customSpecifications","groupName","description","grossUnitPrice");
     var taxRate=ReadNumber(line.GetProperty("taxRate"),linePath+".taxRate");var grossPrice=ReadGrossUnitPrice(line,linePath);
     var unitPrice=grossPrice is {} gross?PricingCalculator.NetUnitPrice(gross,taxRate):ReadNumber(line.GetProperty("unitPrice"),linePath+".unitPrice");
     lines.Add(new AgentCommercialInputLine(ReadOptionalId(line.GetProperty("id"),linePath+".id"),ReadReference(line.GetProperty("productId"),linePath+".productId"),ReadNumber(line.GetProperty("quantity"),linePath+".quantity"),unitPrice,ReadNumber(line.GetProperty("discountPercent"),linePath+".discountPercent"),taxRate,line.TryGetProperty("deliveryDate",out var deliveryDate)?ReadOptionalDate(deliveryDate,linePath+".deliveryDate"):null){GrossUnitPrice=grossPrice});
    }
    if(lines.Count is <1 or >100)throw new RuleViolation("请填写 1～100 行完整明细。");
    draft.Lines=[];var rowIndex=0;
    foreach(var l in lines){var prev=l.Id is Guid lineId?old.Lines.SingleOrDefault(x=>x.Id==lineId&&x.ProductId==l.ProductId):null;if(l.Id is not null&&prev is null)throw new RuleViolation("已有行标识或型号不属于当前单据；替换型号请明确移除旧行并新增。");var grossPrice=l.GrossUnitPrice??(prev?.UnitPrice==l.UnitPrice&&prev?.TaxRate==l.TaxRate?prev.GrossUnitPrice:null);if(prev is null&&!guard.Products.Contains(l.ProductId))throw new RuleViolation("新增行请先查询并选择真实型号。");if(prev is null||prev.Quantity!=l.Quantity||prev.UnitPrice!=l.UnitPrice||prev.GrossUnitPrice!=grossPrice||prev.TaxRate!=l.TaxRate||prev.DiscountPercent!=l.DiscountPercent){audience.RequireAll("product.price.read");guard.ProductPrices=true;}var input=prev is null?new QuoteLineInput{ProductId=l.ProductId}:QuoteLineInput.From(prev);var raw=change.Value[rowIndex++];ReadCommercialLineOptions(raw,input,guard);if(new[]{"specificationId","customSpecifications"}.Any(n=>raw.TryGetProperty(n,out _))&&input.SpecificationId is null&&input.CustomSpecifications is null){var standard=(await db.ProductSpecificationsAsync(executor.CompanyId,input.ProductId,false)).SingleOrDefault(s=>s.IsDefault&&s.Active)??throw new RuleViolation("型号缺少默认规格。");input.SpecificationId=standard.Id;input.SpecificationVersion=standard.Version;}input.Quantity=l.Quantity;input.UnitPrice=l.UnitPrice;input.GrossUnitPrice=grossPrice;input.DiscountPercent=l.DiscountPercent;input.TaxRate=l.TaxRate;input.DeliveryDate=raw.TryGetProperty("deliveryDate",out _)?l.DeliveryDate:prev?.DeliveryDate;if(prev is null||!QuoteLineInput.SameSpecification(input,QuoteLineInput.From(prev))){audience.RequireAll("product.price.read");guard.ProductPrices=true;}draft.Lines.Add(input);}break;
  }
  }
  if(SameCommercialInput(draft,original))throw new RuleViolation("没有需要保存的商业草稿修改。");
  var preview=await SalesService.PrepareAgentUpdateAsync(db,executor,kind,draft);if(draft is OrderDraft order)order.AdjustmentContextHash=preview.AdjustmentContextHash;await CheckAdjustmentAudience(db,audience,preview);var payload=JsonSerializer.Serialize(draft,draft.GetType());var previewJson=JsonSerializer.Serialize(preview);const string operation="update";
  guard.Customers.Add(customer.Id);guard.Products.UnionWith(draft.Lines.Select(l=>l.ProductId));await db.UpdateAgentGuardAsync(requester,conversation,guard);
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=previewJson})});return(preview.AdjustmentReason is not null?"已准备订单资料调整，请核对原因、依据及关联草稿的前后差异；保留成交金额、复核结果及历史单据，相关待发货单同步规格。":"已准备商业草稿修改及重算金额，请核对前后差异和优惠复核影响；尚未修改业务单据。",true);
 }
 static void ApplyOrderAdjustmentChanges(OrderDraft draft,JsonElement changes,JsonElement args,AgentGuard guard)
 {
  CheckFields(changes,"$.changes",[],["title","contact","lineChanges","lineOrder"]);
  if(!changes.EnumerateObject().Any())throw new RuleViolation("没有需要保存的订单资料修改。");
  draft.AdjustmentReason=Rules.Required(OptionalText(args,"reason"),"变更原因",1000);draft.AdjustmentBasis=OptionalText(args,"basis");
  if(changes.TryGetProperty("title",out var title))draft.Title=ReadText(title,"$.changes.title");
  if(changes.TryGetProperty("contact",out _))draft.Contact=ReadContact(changes);
  if(changes.TryGetProperty("lineChanges",out var edits))
  {
   var seen=new HashSet<Guid>();var index=0;
   foreach(var edit in edits.EnumerateArray())
   {
    var path=$"$.changes.lineChanges[{index++}]";CheckFields(edit,path,["lineId"],["description","groupName","customSpecifications","productId","specificationId"]);
    var id=ReadReference(edit.GetProperty("lineId"),path+".lineId");
    if(!seen.Add(id))throw new RuleViolation("同一明细行不能重复修改。");
    var line=draft.Lines.SingleOrDefault(l=>l.Id==id)??throw new RuleViolation("明细行不属于当前订单。");
    if(edit.TryGetProperty("productId",out var product))
    {
     var productId=ReadReference(product,path+".productId");
     if(!guard.Products.Contains(productId))throw new ToolArgumentsException(path+".productId",expected:"已查询目标型号 id",actual:"型号尚未查询");
     if(productId!=line.ProductId&&!edit.TryGetProperty("specificationId",out _))throw new ToolArgumentsException(path+".specificationId",expected:"跨型号纠正须指定目标 SKU",actual:"未指定 SKU");
     line.ProductId=productId;
    }
    if(edit.TryGetProperty("specificationId",out var specification))
    {
     var sku=ReadReference(specification,path+".specificationId");line.SpecificationVersion=ObservedSpecificationVersion(guard,line.ProductId,sku);line.SpecificationId=sku;
    }
    if(edit.TryGetProperty("description",out var description))line.Description=ReadText(description,path+".description");
    if(edit.TryGetProperty("groupName",out var group))line.GroupName=ReadText(group,path+".groupName");
    if(edit.TryGetProperty("customSpecifications",out var custom))line.CustomSpecifications=ReadCustomSpecifications(custom,path+".customSpecifications");
   }
  }
  if(changes.TryGetProperty("lineOrder",out var order))
  {
   var ids=order.EnumerateArray().Select(x=>ReadReference(x,"$.changes.lineOrder[]")).ToArray();
   if(ids.Length!=draft.Lines.Count||ids.Distinct().Count()!=ids.Length||ids.Any(id=>draft.Lines.All(l=>l.Id!=id)))throw new RuleViolation("显示顺序须包含全部现有明细行，且不能重复。");
   draft.Lines=ids.Select(id=>draft.Lines.Single(l=>l.Id==id)).ToList();
  }
 }
 static bool SameCommercialInput(CommercialDraft a,CommercialDraft b)=>a.PriceBasis==b.PriceBasis&&a.Contact==b.Contact&&a.Title==b.Title&&a.Terms==b.Terms&&a.DiscountReason==b.DiscountReason&&a.NegotiatedGross==b.NegotiatedGross&&(a is not QuoteDraft q||b is QuoteDraft p&&q.ValidUntil==p.ValidUntil)&&a.Lines.Count==b.Lines.Count&&a.Lines.Zip(b.Lines).All(x=>QuoteLineInput.Same(x.First,x.Second));
 static async Task<Guid> ConfirmCommercialUpdate(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  CommercialDraft draft=CommercialProposalDraft(p);CommercialUpdatePreview preview;
  try{preview=await SalesService.PrepareAgentUpdateAsync(db,a,p.Kind,draft);}catch(RuleViolation ex)when(IsInvalidProposalPreview(ex)){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await SalesService.SaveCommercialWithinAsync(db,a,draft,p.Id);if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Number);return id;
 }
}
