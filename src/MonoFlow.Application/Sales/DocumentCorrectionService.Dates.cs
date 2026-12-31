using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class DocumentCorrectionService
{
 // Only the selected document date changes; existing commitments and recorded events remain intact.
 static async Task ValidateDateAsync(IWorkspace db,Actor a,Document doc,DateOnly date)
 {
  if(doc.Kind=="order"){
   var order=await SalesService.Load(db,a,doc.Id,true,includeAmounts:false);
   if(order.Lines.Any(l=>l.DeliveryDate<date))throw new RuleViolation("纠正后的订单日期不能晚于已约定交期。");
   if((await db.ServiceCompletionsAsync(a.CompanyId,doc.Id)).Any(s=>!s.Reversed&&s.CompletedDate<date))throw new RuleViolation("纠正后的订单日期不能晚于已有服务完成日期。");
  }
  if(doc.Kind is "order" or "loan")foreach(var reference in await db.DocumentCorrectionRelatedAsync(a.CompanyId,doc.Kind,doc.Id,[])){
   if(reference.Kind!="shipment")continue;
   var shipment=await db.ShipmentAsync(a.CompanyId,reference.Id);
   if(shipment?.ShippedDate<date||shipment?.ReceivedDate<date)throw new RuleViolation("纠正后的日期不能晚于关联发货单的实际发货或签收日期。");
  }
  if(doc.Kind=="contract"){
   var contract=await ContractService.Load(db,a,doc.Id,includeAmounts:false);
   if(contract.SignedDate<date)throw new RuleViolation("纠正后的合同日期不能晚于已有签署日期。");
  }
  if(doc.Kind=="shipment"){
   var shipment=await ShipmentService.Load(db,a,doc.Id);
   if(shipment.ShippedDate<date||shipment.ReceivedDate<date)throw new RuleViolation("纠正后的发货单日期不能晚于实际发货或签收日期。");
  }
  if(doc.Kind=="loan"){
   var loan=await LoanService.Load(db,a,doc.Id);
   if(date>loan.DueDate||loan.Returns.Any(r=>r.ReturnedOn<date)||loan.ClosedDate<date)throw new RuleViolation("借出日期不得晚于应还日期、已有归还日期或结束日期。");
  }
 }
}
