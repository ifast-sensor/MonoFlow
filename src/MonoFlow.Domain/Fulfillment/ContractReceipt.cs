namespace MonoFlow.Domain;

public sealed record ContractReceipt
{
 public Guid Id{get;init;}
 public string Kind{get;init;}="";
 public decimal Amount{get;init;}
 public DateOnly? ReceivedDate{get;init;}
 public string Method{get;init;}="";
 public string Payer{get;init;}="";
 public string ReferenceNo{get;init;}="";
 public bool OrderEvidence{get;init;}
 public Guid? AttachmentId{get;init;}
 public Guid? ReversalOf{get;init;}
 public bool Reversed{get;init;}
 public string Note{get;init;}="";
 public string CreatedByName{get;init;}="";
 public DateTime CreatedAt{get;init;}
}
public sealed class ContractBalance
{
 public Guid ContractId{get;set;}
 public int Revision{get;set;}
 public decimal? Gross{get;set;}
 public decimal? Received{get;set;}
 public decimal? Outstanding{get;set;}
 public decimal? Due{get;set;}
 public decimal? Overdue{get;set;}
 public bool Archived{get;set;}
 public bool SettlementReviewRequired{get;set;}
 public string Status=>SettlementReviewRequired?"结清待复核":Outstanding is null?"待核实":Outstanding<0?"回款超额":Outstanding==0?"已结清":Received==0?"未回款":"部分回款";
 public decimal? Progress=>Gross>0&&Received.HasValue?Math.Round(Received.Value*100/Gross.Value,2):null;
}
public sealed record PaymentAllocation(PaymentMilestone Node,decimal? Received,decimal? Outstanding);
public static class ContractReceiptCalculator
{
 public static string ActionName(string kind)=>kind switch{"settle"=>"复核结清","opening"=>"确认历史已收金额","reverse"=>"冲销回款",_=>"登记回款"};
 public static IReadOnlyList<PaymentAllocation> Allocate(IEnumerable<PaymentMilestone> nodes,decimal? received)
 {
  var result=new List<PaymentAllocation>();
  foreach(var node in nodes.OrderBy(x=>x.Position)){
   decimal? paid=received is decimal available?Math.Min(available,node.Amount):null;
   result.Add(new(node,paid,node.Amount-paid));
   received-=paid;
  }
  return result;
 }
}
