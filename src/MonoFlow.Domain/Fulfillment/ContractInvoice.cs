namespace MonoFlow.Domain;

public sealed record ContractInvoice
{
 public Guid Id{get;init;}
 public int Revision{get;init;}
 public bool Opening{get;init;}
 public decimal Amount{get;init;}
 public DateOnly? IssuedDate{get;init;}
 public string InvoiceNumber{get;init;}="";
 public string Note{get;init;}="";
 public bool OrderEvidence{get;init;}
 public Guid? AttachmentId{get;init;}
 public Guid? ReversalOf{get;init;}
 public bool Reversed{get;init;}
 public string CreatedByName{get;init;}="";
 public DateTime CreatedAt{get;init;}
}

public sealed class InvoiceBalance
{
 public Guid ContractId{get;set;}
 public int Revision{get;set;}
 public decimal? Gross{get;set;}
 public decimal Invoiced{get;set;}
 public decimal? Remaining{get;set;}
 // 没有登记记录不能证明历史上从未开票。
 public string Status=>Remaining is null?"待核实":Remaining<0?"开票超额":Invoiced==0?"未登记开票":Remaining==0?"已全额开票":"部分开票";
}
