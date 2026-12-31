using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record ContractInvoiceInput
{
 public Guid ContractId{get;set;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
 public Guid? OrderId{get;set;}
 public long Version{get;set;}
 public string Operation{get;set;}="record";
 public decimal? Amount{get;set;}
 public DateOnly? IssuedDate{get;set;}
 public string InvoiceNumber{get;set;}="";
 public string Note{get;set;}="";
 public Guid? AttachmentId{get;set;}
 public Guid? ReversalOf{get;set;}
}
public sealed record InvoiceLedger(InvoiceBalance Balance,IReadOnlyList<ContractInvoice> Records);
public sealed record InvoiceChange(string Number,string Title,string Customer,int Revision,decimal Gross,decimal Amount,decimal Before,decimal After,string InvoiceNumber,string? Evidence,ContractInvoice? Original);
public partial interface IWorkspace
{
 Task<InvoiceBalance?> InvoiceBalanceAsync(Guid company,Guid contract);
 Task<IReadOnlyList<ContractInvoice>> InvoicesAsync(Guid company,Guid contract,bool order=false);
 Task SaveInvoiceAsync(Actor a,SettlementTarget c,ContractInvoiceInput input,InvoiceChange change);
}

public sealed class ContractInvoiceService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<InvoiceLedger?> GetAsync(Guid id)=>run.Query(async(db,a)=>await Ledger(db,a,await ContractService.Load(db,a,id,includeAmounts:false)));
 public Task<InvoiceLedger> GetOrderAsync(Guid id)=>run.Query(async(db,a)=>{
  var target=await SettlementTarget.Load(db,a,Guid.Empty,id);
  return await OrderLedger(db,target,target.Access.Can(a,"order.attachment.read"));
 });
 internal static async Task<InvoiceLedger> OrderLedger(IWorkspace db,SettlementTarget target,bool attachments)
 {
  var rows=await db.InvoicesAsync(target.CompanyId,target.Id,true);
  return new(target.Order!.Invoices,attachments?rows:rows.Select(r=>r with{AttachmentId=null}).ToArray());
 }
 public Task<InvoiceChange> PreviewAsync(ContractInvoiceInput input)=>run.Query((db,a)=>PreviewWithin(db,a,input));
 public Task<Guid> SaveAsync(ContractInvoiceInput input,Guid key)=>run.Write((db,a)=>SaveWithin(db,a,input,key));
 internal static async Task<InvoiceLedger?> Ledger(IWorkspace db,Actor a,Contract c,bool attachments=true)
 {
  var auth=ResourceAuthorization.For(c);
  if(a.IsCustomer||!auth.Can(a,"contract.view","contract.amount.read"))return null;
  var balance=await db.InvoiceBalanceAsync(a.CompanyId,c.Id);
  if(balance is null)return null;
  var rows=await db.InvoicesAsync(a.CompanyId,c.Id);
  // Evidence filed before signing stays on the source order and keeps its original access scope.
  var files=attachments&&auth.Can(a,"contract.attachment.read");
  rows=rows.Select(r=>files&&!r.OrderEvidence?r:r with{AttachmentId=null}).ToArray();
  return new(balance,rows);
 }
 public static string[] Permissions(string operation)=>operation switch{
  "record" or "opening"=>["contract.view","contract.amount.read","contract.invoice.write"],
  "reverse"=>["contract.view","contract.amount.read","contract.invoice.reverse"],
  _=>throw new RuleViolation("开票操作无效。")
 };
 static async Task<SettlementTarget> Authorize(IWorkspace db,Actor a,ContractInvoiceInput input,bool writing=false)
 {
  var c=await SettlementTarget.Load(db,a,input.ContractId,input.OrderId,writing);
  var auth=c.Access;
  auth.Require(a,c.IsOrder?SettlementTarget.Permissions(input.Operation,"invoice"):Permissions(input.Operation));
  if(input.AttachmentId.HasValue)auth.Require(a,c.Kind+".attachment.read");
  return c;
 }
 internal static async Task<InvoiceChange> PreviewWithin(IWorkspace db,Actor a,ContractInvoiceInput input)
  =>await Validate(db,await Authorize(db,a,input),input);
 static async Task<InvoiceChange> Validate(IWorkspace db,SettlementTarget c,ContractInvoiceInput input)
 {
  BusinessExecutor.Version(c.Version,input.Version);
  var balance=c.Order?.Invoices??await db.InvoiceBalanceAsync(c.CompanyId,c.Id)??throw new RuleViolation("请先签署合同再登记开票。");
  if(balance.Gross is not decimal gross)throw new RuleViolation("请先核实合同总额。");
  Rules.Length(input.Note,1000);Rules.Length(input.InvoiceNumber,100);
  var number=input.InvoiceNumber.Trim();
  var before=balance.Invoiced;
  decimal amount,after;
  ContractInvoice? original=null;
  if(input.Operation=="opening"){
   if(balance.Remaining.HasValue)throw new RuleViolation("历史已开票金额已确认，请勿重复登记。");
   if(input.ReversalOf.HasValue||input.IssuedDate.HasValue||number.Length>0)throw new RuleViolation("确认历史已开票金额时，只需填写此前的开票总额。");
   if(input.Amount is not decimal opening||opening<0||opening>gross||PricingCalculator.Round(opening)!=opening)
    throw new RuleViolation("请填写历史已开票金额，不能小于 0 或超过单据总额，最多两位小数。");
   amount=after=opening;
  }else if(input.Operation=="record"){
   if(balance.Remaining is null)throw new RuleViolation("请先确认历史已开票金额，不含本次开票。此前没开过票就填 0。");
   if(input.ReversalOf.HasValue)throw new RuleViolation("仅冲销时指定原开票记录。");
   if(input.Amount is not decimal value||value<=0||value>gross-before||PricingCalculator.Round(value)!=value)
    throw new RuleViolation("开票金额须为正数，最多两位小数，且不能超过剩余可开金额。");
   if(input.IssuedDate is not DateOnly date||date>BusinessDate.Today||date.Year<2000)throw new RuleViolation("请填写有效且不晚于今天的开票日期。");
   if(number.Length>0&&(await db.InvoicesAsync(c.CompanyId,c.Id,c.IsOrder)).Any(i=>!i.Reversed&&i.ReversalOf is null&&string.Equals(i.InvoiceNumber,number,StringComparison.OrdinalIgnoreCase)))
    throw new RuleViolation("已登记该发票号码。");
   amount=value;after=before+amount;
  }else{
   Rules.Required(input.Note,"冲销原因",1000);
   if(input.Amount.HasValue||input.IssuedDate.HasValue||number.Length>0)throw new RuleViolation("冲销时金额、发票号码和开票日期由原记录确定。");
   var rows=await db.InvoicesAsync(c.CompanyId,c.Id,c.IsOrder);
   original=rows.SingleOrDefault(i=>i.Id==input.ReversalOf&&!i.Reversed&&i.ReversalOf is null)
    ??throw new RuleViolation("原开票记录不存在或已冲销。");
   if(original.Opening&&rows.Any(r=>!r.Opening&&!r.Reversed&&r.ReversalOf is null))throw new RuleViolation("请先冲销后来登记的开票记录，再冲销历史已开票金额。");
   amount=original.Amount;after=before-amount;number=original.InvoiceNumber;
  }
  string? evidence=null;
  if(input.AttachmentId is Guid id){
   var file=await db.AttachmentAsync(c.CompanyId,id);
   if(file is null||!c.Owns(file)||file.RemovedAt.HasValue||file.ReplacedById.HasValue)throw new RuleViolation("请选择当前单据的有效附件作为开票凭证。");
   evidence=file.Name;
  }
  return new(c.Number,c.Title,c.CustomerName,balance.Revision,gross,amount,before,after,number,evidence,original);
 }
 internal static async Task<Guid> SaveWithin(IWorkspace db,Actor a,ContractInvoiceInput input,Guid key)
 {
  await db.LockSalesAsync(a.CompanyId);
  var c=await Authorize(db,a,input,true);
  return await BusinessExecutor.Once(db,a,c.Kind+".invoice."+input.Operation,key,input,async()=>{
   var change=await Validate(db,c,input);
   await db.SaveInvoiceAsync(a,c,input,change);
   return c.Id;
  });
 }
 internal static async Task CheckAmount(IWorkspace db,Guid company,Guid id,decimal? amount)
 {
  var balance=await db.InvoiceBalanceAsync(company,id);
  if(balance?.Invoiced>0&&(amount is null||amount<balance.Invoiced))
   throw new RuleViolation("合同总额不能低于有效已开票金额，请先核对开票记录。");
 }
}
