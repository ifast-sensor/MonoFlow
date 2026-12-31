using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed class LoanDraft
{
 public string Purpose{get;set;}="borrow";public Guid? ContractId{get;set;}
 public Guid Id{get;set;}=Guid.NewGuid();public long Version{get;set;}public Guid CustomerId{get;set;}public Guid HandlerId{get;set;}public string CustomerName{get;set;}="";
 public DateOnly LoanDate{get;set;}=BusinessDate.Today;public DateOnly DueDate{get;set;}=BusinessDate.Today.AddDays(7);
 public string Borrower{get;set;}="";public string Phone{get;set;}="";public string Reason{get;set;}="";public string Note{get;set;}="";
 public List<LoanLineDraft> Lines{get;set;}=[];
}
public sealed class LoanLineDraft
{
 public Guid Id{get;set;}public Guid ProductId{get;set;}public string ProductCode{get;set;}="";public string ProductName{get;set;}="";public string Unit{get;set;}="";
 public decimal Quantity{get;set;}public List<string> Serials{get;set;}=[];
}
public sealed record LoanReturnCommand(Guid LoanId,long Version,Guid Key,DateOnly ReturnedOn,string Note,Dictionary<Guid,decimal> Quantities);
public sealed record LoanCloseCommand(Guid LoanId,long Version,Guid Key,DateOnly Date,string Reason);

public sealed class LoanQuery : ListQuery
{
 public string Purpose{get;set;}="all";public Guid? ContractId{get;set;}
 public string Status{get;set;}="all";public Guid? CustomerId{get;set;}public DateOnly? DueThrough{get;set;}
 public override void Validate()
 {
  base.Validate();if(Purpose!="all"&&!LoanPurposes.Contains(Purpose))throw new RuleViolation("租借用途无效。");if(ContractId==Guid.Empty)throw new RuleViolation("合同标识无效。");
  if(Status is not ("all" or "open" or "overdue" or "returned" or "closed"))throw new RuleViolation("租借状态筛选无效。");
  if(CustomerId==Guid.Empty)throw new RuleViolation("客户筛选条件无效。");
 }
}
public sealed class LoanPageItem
{
 public string[] ProductNames{get;set;}=[];
 public string ProductSummary=>string.Join("、",ProductNames.Take(2))+(ProductNames.Length>2?$" 等{ProductNames.Length}项":"");
 public string ProductDetails=>string.Join("、",ProductNames);
 public string Purpose{get;set;}="borrow";
 public Guid Id{get;set;}public string Number{get;set;}="";public Guid CustomerId{get;set;}public string CustomerName{get;set;}="";
 public DateOnly LoanDate{get;set;}public DateOnly DueDate{get;set;}public string Status{get;set;}="";public long Version{get;set;}public string Borrower{get;set;}="";
 public Guid HandlerId{get;set;}public string HandlerName{get;set;}="";public int LineCount{get;set;}
 public string QuantitySummary{get;set;}="";public string OutstandingSummary{get;set;}="";public bool Overdue{get;set;}
}

public sealed record LoanProductOption(Guid Id,string Code,string Name,string Unit);
public sealed record AgentLoanPreviewLine(Guid Id,int Position,Guid ProductId,string ProductCode,string ProductName,string Unit,decimal Quantity,decimal Returned,decimal Outstanding,decimal ThisReturn,IReadOnlyList<string> Serials);
public sealed record AgentLoanPreview(string Operation,Guid LoanId,string Number,Guid CustomerId,string CustomerCode,string CustomerName,Guid HandlerId,string HandlerName,Guid ExecutorId,string ExecutorName,DateOnly LoanDate,DateOnly DueDate,string Borrower,string Phone,string Reason,string Note,string Status,string ResultingStatus,IReadOnlyList<AgentLoanPreviewLine> Lines)
{
 public string Purpose{get;init;}="borrow";public Guid? ContractId{get;init;}public string ContractNumber{get;init;}="";
}

public partial interface IWorkspace
{
 Task<Loan?> LoanAsync(Guid company,Guid id);
 Task<PageResult<LoanPageItem>> LoanPageAsync(IReadOnlyList<Actor> audience,LoanQuery query);
 Task<PageResult<LoanProductOption>> LoanProductPageAsync(Guid company,ListQuery query);
 Task CreateLoanAsync(Actor actor,LoanDraft input);
 Task UpdateLoanAsync(Actor actor,LoanDraft input,Loan previous);
 Task LockLoanAsync(Guid company,Guid id);
 Task ReturnLoanAsync(Actor actor,Loan loan,LoanReturnCommand command,string status);
 Task CloseLoanAsync(Actor actor,Loan loan,LoanCloseCommand command);
 Task<Dictionary<Guid,decimal>> LoanReturnedQuantitiesAsync(Guid company,Guid loan);
}
