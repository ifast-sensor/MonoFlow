using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class DocumentCorrectionService
{
 static T Copy<T>(T value)=>JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
 static async Task<List<SalesLine>?> ReadCommercialAsync(IWorkspace db,Actor a,Document doc,bool required)
 {
  if(doc.Kind=="order"){
   var d=await SalesService.Load(db,a,doc.Id,true,includeAmounts:false);
   if(!ResourceAuthorization.For("order",d.Access).Can(a,"order.amount.read")){if(required)a.Require("order.amount.read",d.Access);return null;}
   return (await SalesService.Load(db,a,doc.Id,true)).Lines;
  }
  if(doc.Kind=="contract"){
   var d=await ContractService.Load(db,a,doc.Id,includeAmounts:false);
   if(!ResourceAuthorization.For(d).Can(a,"contract.amount.read")){if(required)a.Require("contract.amount.read",d.Access);return null;}
   return (await ContractService.Load(db,a,doc.Id)).Lines;
  }
  return null;
 }
 static async Task<DocumentCorrectionDocument> CorrectValuesAsync(IWorkspace db,Actor a,DocumentCorrectionInput input,Document initial,Document doc,List<DocumentCorrectionRow> rows,(DocumentCorrectionEdit Edit,DocumentCorrectionReference Root,Guid RootLine)[] edits)
 {
  var own=doc.Kind==initial.Kind&&doc.Id==initial.Id;
  var date=own&&input.Date is {} proposed&&proposed!=doc.Date?proposed:(DateOnly?)null;
  if(date is {} changedDate)await ValidateDateAsync(db,a,doc,changedDate);
  var contractFlags=doc.Kind=="contract"?await ContractService.Load(db,a,doc.Id,includeAmounts:false):null;
  var inventoryContract=contractFlags?.IndependentDraft==true;
  var historicalContract=contractFlags?.DirectArchive==true;
  if(inventoryContract&&edits.Any(e=>e.Edit.UnitPrice.HasValue||e.Edit.GrossUnitPrice.HasValue||e.Edit.TaxRate.HasValue||e.Edit.DiscountPercent.HasValue))throw new RuleViolation("租赁物件清单不计售价，租金请在合同约定中核对。");
  var monetary=!inventoryContract && input.Kind is "order" or "contract" && edits.Any(e=>e.Edit.HasCommercialChanges) && doc.Kind is "order" or "contract";
  var before=monetary?await ReadCommercialAsync(db,a,doc,true):null;
  var lines=before is null?null:Copy(before);
  for(var index=0;index<rows.Count;index++){
   var row=rows[index];var source=doc.Lines.Single(l=>l.Id==row.Id);
   var edit=edits.Single(e=>e.Root==source.Root&&e.RootLine==source.RootLine).Edit;
   // Commercial quantities belong to order/contract rows. Shipment quantities describe actual delivery.
   var apply=own||(input.Kind is "order" or "contract" && doc.Kind is "order" or "contract");
   if(!apply)continue;
   if(edit.ClearFields is {Length:>0} fields){
    if(!historicalContract||edit.Add||edit.Remove||fields.Any(f=>f is not ("price" or "taxRate" or "discountPercent")))
     throw new RuleViolation("仅可将已有历史合同明细的单价、税率或减免恢复为未记录。");
    if((fields.Contains("price")&&(edit.UnitPrice.HasValue||edit.GrossUnitPrice.HasValue))||
       (fields.Contains("taxRate")&&edit.TaxRate.HasValue)||(fields.Contains("discountPercent")&&edit.DiscountPercent.HasValue))
     throw new RuleViolation("同一字段不能同时填写并清空。");
   }
   if(edit.Remove){
    if(edit.ProductId!=Guid.Empty||edit.SpecificationId!=Guid.Empty||edit.Quantity.HasValue||edit.Description is not null||edit.GroupName is not null||edit.UnitPrice.HasValue||edit.GrossUnitPrice.HasValue||edit.DiscountPercent.HasValue||edit.TaxRate.HasValue||edit.ReplaceCustomization)throw new RuleViolation("删除行不能同时修改该行内容。");
    if(!await db.CanRemoveCorrectionLineAsync(a.CompanyId,doc.Kind,doc.Id,row.Id))throw new RuleViolation("此行已有发货、履约或历史合同引用，不能删除；请先核对来源和历史业务。");
    lines?.RemoveAll(l=>l.Id==row.Id);rows[index]=row with{Removed=true,BeforeCommercial=before?.SingleOrDefault(l=>l.Id==row.Id)};continue;
   }
   if(edit.Add){
    if(inventoryContract&&row.After.Kind!=ProductKinds.Goods)throw new RuleViolation("租赁物件清单只支持实物产品。");
    if(edit.Quantity is null)throw new RuleViolation("新增行须明确数量。");
    if(!historicalContract&&doc.Kind!="loan"&&!inventoryContract&&(edit.TaxRate is null||edit.DiscountPercent is null||(!edit.UnitPrice.HasValue&&!edit.GrossUnitPrice.HasValue)))throw new RuleViolation("新增行须明确数量、单价、税率和减免。");
    var identity=row.After;lines?.Add(new SalesLine{PriceRevision=0,TierMinimum=1,PriceSource=historicalContract?PricingCalculator.UnrecordedPriceSource:"manual",Id=row.Id,Position=row.Position,SourceLineId=doc.Kind=="contract"&&source.Root.Kind=="order"?source.RootLine:null,ProductId=identity.ProductId,ProductCode=identity.ProductCode,ProductName=identity.ProductName,Brand=identity.Brand,Manufacturer=identity.Manufacturer,Kind=identity.Kind,Unit=identity.Unit,ParameterSnapshot=identity.ParameterSnapshot,SpecificationJson=identity.SpecificationJson});
    row=row with{Added=true};
    if(inventoryContract)row=row with{Commercial=new SalesLine{UnitPrice=0,DiscountPercent=0,TaxRate=0,OriginalNet=0,OriginalTax=0,OriginalGross=0,AllocatedDiscount=0,Net=0,Tax=0,Gross=0,PriceRevision=0,TierMinimum=1,PriceSource="manual",Id=row.Id,Position=row.Position,ProductId=identity.ProductId,ProductCode=identity.ProductCode,ProductName=identity.ProductName,Brand=identity.Brand,Manufacturer=identity.Manufacturer,Kind=identity.Kind,Unit=identity.Unit,ParameterSnapshot=identity.ParameterSnapshot,SpecificationJson=identity.SpecificationJson,Quantity=edit.Quantity!.Value,Description=edit.Description??"",GroupName=edit.GroupName??""}};
   }
   if(edit.Description is {} description){if(doc.Kind is "shipment" or "loan")throw new RuleViolation("此类明细不记录商业说明。");if(description.Length>2000)throw new RuleViolation("明细说明最多 2000 字。");if(description!=source.Description)row=row with{BeforeDescription=source.Description,Description=description};}
   if(edit.GroupName is {} group){if(doc.Kind=="loan")throw new RuleViolation("租借明细不记录商业分组。");if(group.Length>80)throw new RuleViolation("明细分组最多 80 字。");if(group!=source.GroupName)row=row with{BeforeGroupName=source.GroupName,GroupName=group};}
   if(edit.Quantity is {} quantity&&(edit.Add||quantity!=source.Quantity)){
    if(!QuantityRules.Valid(quantity,row.After.Unit))throw new RuleViolation("请填写有效的明细数量。");
    if(!edit.Add)await ValidateQuantityAsync(db,a,doc,source,quantity);
    else if(doc.Kind=="order"&&doc.Status=="closed")throw new RuleViolation("已关闭订单不能新增待交付明细，请先重新打开订单。");
    row=row with{CorrectedQuantity=quantity};
   }
   if(doc.Kind is "shipment" or "loan" &&(edit.UnitPrice.HasValue||edit.GrossUnitPrice.HasValue||edit.DiscountPercent.HasValue||edit.TaxRate.HasValue))throw new RuleViolation("发货单和租借台账不记录价格，请纠正对应订单或合同。");
   if(lines is not null){
    var l=lines.Single(l=>l.Id==row.Id);
    if(edit.ClearFields is {} cleared){
     if(cleared.Contains("price")){l.UnitPrice=null;l.GrossUnitPrice=null;l.PriceSource=PricingCalculator.UnrecordedPriceSource;}
     if(cleared.Contains("taxRate"))l.TaxRate=null;
     if(cleared.Contains("discountPercent"))l.DiscountPercent=null;
    }
    l.Quantity=edit.Quantity??l.Quantity;l.Description=edit.Description??l.Description;l.GroupName=edit.GroupName??l.GroupName;
    if(edit.UnitPrice.HasValue&&edit.GrossUnitPrice.HasValue)throw new RuleViolation("同一行请只提交含税或未税单价之一。");
    if(edit.UnitPrice is {} net){l.UnitPrice=net;l.GrossUnitPrice=null;}
    if(edit.GrossUnitPrice is {} gross)l.GrossUnitPrice=gross;
    if(edit.UnitPrice.HasValue||edit.GrossUnitPrice.HasValue||(!historicalContract&&(edit.DiscountPercent.HasValue||edit.TaxRate.HasValue)))l.PriceSource="manual";
    l.TaxRate=edit.TaxRate??l.TaxRate;l.DiscountPercent=edit.DiscountPercent??l.DiscountPercent;
   }
   rows[index]=row;
  }
  if(inventoryContract&&doc.Lines.Count-rows.Count(r=>r.Removed) is <1 or >100)throw new RuleViolation("租赁物件明细须保留 1～100 行。");
  if(historicalContract&&lines is {Count:>100})throw new RuleViolation("合同明细最多 100 行。");
  string? correctedStatus=null;
  if(doc.Kind=="loan"){
   var loan=await LoanService.Load(db,a,doc.Id);var remaining=doc.Lines.Where(l=>!rows.Any(r=>r.Id==l.Id&&r.Removed)).ToArray();
   if(remaining.Length is <1 or >100)throw new RuleViolation("租借明细须保留 1～100 行。");
   var state=loan.Status=="closed"||!rows.Any(r=>r.CorrectedQuantity.HasValue||r.Added||r.Removed)?loan.Status:remaining.All(l=>(rows.SingleOrDefault(r=>r.Id==l.Id)?.CorrectedQuantity??l.Quantity)==(loan.Lines.SingleOrDefault(x=>x.Id==l.Id)?.Returned??0))?"returned":"open";
   if(state!=doc.Status)correctedStatus=state;
  }
  var result=new DocumentCorrectionDocument(doc.Kind,doc.Id,doc.Number,doc.Version,doc.VersionId,doc.Status,rows){Date=doc.Date,CorrectedDate=date,CorrectedStatus=correctedStatus,HistoricalArchive=historicalContract};
  if(lines is null||before is null||!rows.Any(r=>r.Added||r.Removed)&&!lines.Any(l=>CommercialChanged(before.Single(b=>b.Id==l.Id),l)))return result;
  decimal? negotiated=null;Contract? contract=null;
  if(doc.Kind=="order"){
   negotiated=(await SalesService.Load(db,a,doc.Id,true)).NegotiatedGross;
  }else{
   contract=await ContractService.Load(db,a,doc.Id);
   if(contract.OrderId is {} orderId){var source=await SalesService.Load(db,a,orderId,true);negotiated=source.NegotiatedGross;}
  }
  // Historical archives keep an independent agreed total, may have empty lines and may omit prices.
  PricingTotals? totals=null;
  if(historicalContract)foreach(var l in lines)PricingCalculator.CalculateLine(l,allowIncomplete:true);
  else totals=PricingCalculator.Calculate(lines,negotiated);
  foreach(var l in lines){
   var original=before.SingleOrDefault(b=>b.Id==l.Id);if(original is not null&&!CommercialChanged(original,l))continue;
   var index=rows.FindIndex(r=>r.Id==l.Id);
   var row=index>=0?rows[index]:new DocumentCorrectionRow(l.Id,l.Position,l.Quantity,Identity(l),Identity(l));
   row=row with{BeforeCommercial=original,Commercial=l};if(index>=0)rows[index]=row;else rows.Add(row);
  }
  if(historicalContract)return result;
  if(doc.Kind=="order"&&await db.OrderSettlementAsync(a.CompanyId,doc.Id) is {ContractId:null} settlement)
   settlement.RequireCoverage(totals!.Gross);
  result=result with{BeforeTotals=new(before.Sum(l=>l.OriginalGross??0),before.Sum(l=>l.Net??0),before.Sum(l=>l.Tax??0),before.Sum(l=>l.Gross??0)),Totals=totals!};
  if(contract is not null&&totals is {} total&&total.Gross!=before.Sum(l=>l.Gross??0)){
   if(contract.Amount!=before.Sum(l=>l.Gross??0))throw new RuleViolation("合同有独立约定总额，不能按明细自动改总额；请先核对原约定金额。");
   var payments=Copy(own&&input.Payments is not null?input.Payments:contract.Payments);
   if(payments.Count>0){
    if(input.Payments is null&&payments.All(p=>p.Percentage is null)&&payments.Sum(p=>p.Amount)!=total.Gross)throw new RuleViolation("固定付款计划合计与纠正后金额不一致，请从合同入口一并填写核对后的付款节点；不能自动分配差额。");
    ContractRules.Payments(payments,total.Gross);
   }else if(contract.Payments.Count>0)throw new RuleViolation("不能通过录入纠正清空已有付款计划。");
   result=result with{BeforeAmount=contract.Amount,Amount=total.Gross,BeforePayments=contract.Payments,Payments=payments};
  }
  if(input.Payments is not null&&own&&result.Payments is null)throw new RuleViolation("付款计划仅随合同金额纠正一并核对；本次合同金额没有变化。");
  return result;
 }
 static bool CommercialChanged(SalesLine a,SalesLine b)=>PricingCalculator.HasRecordedPrice(a)!=PricingCalculator.HasRecordedPrice(b)||a.Quantity!=b.Quantity||a.UnitPrice!=b.UnitPrice||a.GrossUnitPrice!=b.GrossUnitPrice||a.DiscountPercent!=b.DiscountPercent||a.TaxRate!=b.TaxRate||a.Net!=b.Net||a.Tax!=b.Tax||a.Gross!=b.Gross||a.OriginalGross!=b.OriginalGross||a.AllocatedDiscount!=b.AllocatedDiscount;
 static async Task ValidateQuantityAsync(IWorkspace db,Actor a,Document doc,Row row,decimal quantity)
 {
  if(doc.Kind=="order"){
   var order=await SalesService.Load(db,a,doc.Id,true,includeAmounts:false);var line=order.Lines.Single(l=>l.Id==row.Id);
   var consumed=line.FulfilledQuantity+line.TerminatedQuantity;
   if(quantity<consumed)throw new RuleViolation("纠正后数量不能小于已发货、已完成服务和已终止数量之和；请先核对履约记录。");
   if(order.Status=="closed"&&quantity!=consumed)throw new RuleViolation("已关闭订单不能通过录入纠正产生新的待交付数量，请先办理重新打开。");
   foreach(var related in await db.DocumentCorrectionRelatedAsync(a.CompanyId,"order",order.Id,[line.Id])){
    if(related.Kind!="shipment")continue;var shipment=await ShipmentService.Load(db,a,related.Id);
    if(shipment.Status=="draft"&&shipment.Lines.Where(l=>l.OrderItemId==line.Id).Sum(l=>l.Quantity)>quantity-consumed)throw new RuleViolation("纠正后剩余数量不足以覆盖现有待发货单，请先调整待发货明细。");
   }
  }
  if(doc.Kind=="loan"){
   var loan=await LoanService.Load(db,a,doc.Id);var line=loan.Lines.Single(l=>l.Id==row.Id);
   var shipped=(await db.LoanShippedQuantitiesAsync(a.CompanyId,loan.Id)).GetValueOrDefault(row.Id);
   if(quantity<line.Returned||quantity<shipped||quantity<line.Serials.Count)throw new RuleViolation("租借数量不能小于已归还、已发出或已有序列号数量。");
   foreach(var related in await db.DocumentCorrectionRelatedAsync(a.CompanyId,"loan",loan.Id,[line.Id])){
    var pending=await ShipmentService.Load(db,a,related.Id);if(pending.Status=="draft"&&pending.Lines.Where(l=>l.LoanItemId==line.Id).Sum(l=>l.Quantity)>quantity-shipped)throw new RuleViolation("纠正后租借数量不足以覆盖待发货单。");
   }
  }
  if(doc.Kind!="shipment")return;
  var s=await ShipmentService.Load(db,a,doc.Id);var item=s.Lines.Single(l=>l.Id==row.Id);
  var returned=(await db.ReturnedQuantitiesAsync(a.CompanyId,s.Id)).GetValueOrDefault(item.Id);
  if(quantity<item.Corrected+returned||quantity<item.Serials.Count)throw new RuleViolation("纠正后数量不能小于已冲正/退货数量或已有序列号数量。");
  var posted=s.Status is "posted" or "received";var delta=quantity-item.Quantity;
  if(item.OrderId is {} orderId){
   var order=await SalesService.Load(db,a,orderId,true,includeAmounts:false);var available=item.OrderItemId is Guid sourceId?order.Lines.Single(l=>l.Id==sourceId).RemainingQuantity:0;
   if(delta>0&&(posted?delta:quantity)>available)throw new RuleViolation("纠正后发货数量超过订单可交付数量。");
   if(order.Status=="closed"&&delta!=0)throw new RuleViolation("关联订单已关闭，请先重新打开订单再纠正发货数量。");
  }
  if(s.LoanId is {} loanId){
   var loan=await LoanService.Load(db,a,loanId);var line=loan.Lines.Single(l=>l.Id==item.LoanItemId);
   var shipped=(await db.LoanShippedQuantitiesAsync(a.CompanyId,loanId)).GetValueOrDefault(line.Id);
   if(shipped+(posted?delta:quantity)>line.Quantity)throw new RuleViolation("纠正后发货数量超过租借数量。");
  }
 }
}
