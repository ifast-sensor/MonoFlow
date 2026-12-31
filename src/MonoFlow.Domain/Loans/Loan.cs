namespace MonoFlow.Domain;
public static class LoanPurposes
{
 public static bool Contains(string value)=>value is "borrow" or "rental";
 public static string Label(string value)=>value=="rental"?"租用":"借用";
}
public static class LoanStatuses
{
 public const string Open="open",Returned="returned",Closed="closed";
 public static bool Contains(string value)=>value is Open or Returned or Closed;
}
public sealed class Loan
{
 public string Purpose{get;set;}="borrow";public Guid? ContractId{get;set;}public string ContractNumber{get;set;}="";
 public Guid Id{get;set;}=Guid.NewGuid();public Guid CompanyId{get;set;}public Guid CustomerId{get;set;}public string CustomerName{get;set;}="";
 public string Number{get;set;}="";public DateOnly NumberingDate{get;set;}=BusinessDate.Today;public DateOnly LoanDate{get;set;}=BusinessDate.Today;public DateOnly DueDate{get;set;}=BusinessDate.Today;
 public string Borrower{get;set;}="";public string Phone{get;set;}="";public string Reason{get;set;}="";public string Note{get;set;}="";
 public string Status{get;set;}=LoanStatuses.Open;public DateOnly? ClosedDate{get;set;}public string? ClosedReason{get;set;}
 public Guid HandlerId{get;set;}public string HandlerName{get;set;}="";public long Version{get;set;}
 public string CreatedByName{get;set;}="";public DateTime CreatedAt{get;set;}
 public List<LoanLine> Lines{get;set;}=[];public List<LoanReturn> Returns{get;set;}=[];
 public ResourceAccess Access=>new(CompanyId,HandlerId);
 public bool IsOverdue=>Status==LoanStatuses.Open&&DueDate<BusinessDate.Today;
}
public sealed class LoanLine
{
 public Guid Id{get;set;}=Guid.NewGuid();public Guid LoanId{get;set;}public int Position{get;set;}public Guid ProductId{get;set;}
 public string ProductCode{get;set;}="";public string ProductName{get;set;}="";public string Unit{get;set;}="";public decimal Quantity{get;set;}public decimal Returned{get;set;}
 public List<LoanSerial> Serials{get;set;}=[];
 public decimal Outstanding=>Quantity-Returned;
}
public sealed class LoanSerial
{
 public Guid Id{get;set;}=Guid.NewGuid();public Guid LoanItemId{get;set;}public int Position{get;set;}public string Serial{get;set;}="";
}
public sealed class LoanReturn
{
 public Guid Id{get;set;}=Guid.NewGuid();public Guid LoanId{get;set;}public Guid LoanItemId{get;set;}public decimal Quantity{get;set;}public DateOnly ReturnedOn{get;set;}
 public string Note{get;set;}="";public string Actor{get;set;}="";public DateTime CreatedAt{get;set;}
 public int Position{get;set;}public string ProductCode{get;set;}="";public string ProductName{get;set;}="";public string Unit{get;set;}="";
}
