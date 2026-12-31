namespace MonoFlow.Domain;

// Revision 0 identifies entries made before a contract was signed.
public sealed class OrderSettlement
{
 public Guid OrderId {get;set;}
 public string ContractNumber {get;set;}="";
 public Guid? ContractId {get;set;}
 public int Revision {get;set;}
 public decimal? Gross {get;set;}
 public decimal? Received {get;set;}
 public decimal? Outstanding {get;set;}
 public decimal? Due {get;set;}
 public decimal? Overdue {get;set;}
 public bool SettlementReviewRequired {get;set;}
 public decimal Invoiced {get;set;}
 public decimal? Remaining {get;set;}
 public ContractBalance Balance=>new(){ContractId=ContractId??Guid.Empty,Revision=Revision,Gross=Gross,
  Received=Received,Outstanding=Outstanding,Due=Due,Overdue=Overdue,SettlementReviewRequired=SettlementReviewRequired};
 public InvoiceBalance Invoices=>new(){ContractId=ContractId??Guid.Empty,Revision=Revision,Gross=Gross,Invoiced=Invoiced,Remaining=Remaining};
 public void RequireCoverage(decimal? amount)
 {
  if(Received>0&&(amount is null||amount<Received))throw new RuleViolation("结算总额不能低于订单已回款金额，请先核对回款。");
  if(Invoiced>0&&(amount is null||amount<Invoiced))throw new RuleViolation("结算总额不能低于订单已开票金额，请先核对开票记录。");
 }
}
