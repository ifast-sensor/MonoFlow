using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record ContractReceiptInput
{
 public Guid ContractId{get;set;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
 public Guid? OrderId{get;set;}
 public long Version{get;set;}
 public string Operation{get;set;}="record";
 public decimal? Amount{get;set;}
 public DateOnly? ReceivedDate{get;set;}
 public string Method{get;set;}="";
 public string Payer{get;set;}="";
 public string ReferenceNo{get;set;}="";
 public string Note{get;set;}="";
 public Guid? AttachmentId{get;set;}
 public Guid? ReversalOf{get;set;}
}
public sealed record ContractLedger(ContractBalance Balance,IReadOnlyList<PaymentAllocation> Payments,IReadOnlyList<ContractReceipt> Records);
public sealed record ReceiptChange(string Number,string Title,string Customer,int Revision,decimal Gross,decimal Amount,decimal? Before,decimal? After,string? Evidence)
{
 public ContractReceipt? Original{get;init;}
 public bool SettlementReviewRequired{get;init;}
}
public partial interface IWorkspace
{
 Task<ContractBalance?> ContractBalanceAsync(Guid company,Guid contract);
 Task<IReadOnlyList<ContractReceipt>> ContractReceiptsAsync(Guid company,Guid contract,bool order=false);
 Task SaveReceiptAsync(Actor actor,SettlementTarget contract,ContractReceiptInput input,ReceiptChange change,bool bump=true);
}

public sealed class ContractReceiptService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<ContractLedger?> GetAsync(Guid id)=>run.Query(async(db,a)=>await Ledger(db,a,await ContractService.Load(db,a,id)));
 public Task<ContractLedger> GetOrderAsync(Guid id)=>run.Query(async(db,a)=>{
  var target=await SettlementTarget.Load(db,a,Guid.Empty,id);
  return await OrderLedger(db,target,target.Access.Can(a,"order.attachment.read"));
 });
 internal static async Task<ContractLedger> OrderLedger(IWorkspace db,SettlementTarget target,bool attachments)
 {
  var rows=await db.ContractReceiptsAsync(target.CompanyId,target.Id,true);
  return new(target.Order!.Balance,[],attachments?rows:rows.Select(r=>r with{AttachmentId=null}).ToArray());
 }
 public Task<ReceiptChange> PreviewAsync(ContractReceiptInput input)=>run.Query((db,a)=>PreviewWithin(db,a,input));
 public Task<Guid> SaveAsync(ContractReceiptInput input,Guid key)=>run.Write((db,a)=>SaveWithin(db,a,input,key));
 internal static async Task<ContractLedger?> Ledger(IWorkspace db,Actor a,Contract c,bool attachments=true)
 {
  var auth=ResourceAuthorization.For(c);
  if(a.IsCustomer||!auth.Can(a,"contract.view","contract.amount.read"))return null;
  var balance=await db.ContractBalanceAsync(a.CompanyId,c.Id);
  if(balance is null)return null;
  var effective=balance.Revision==c.Revision?c:(await db.ContractAsync(a.CompanyId,c.Id,balance.Revision))!;
  var records=await db.ContractReceiptsAsync(a.CompanyId,c.Id);
  // Evidence filed before signing stays on the source order and keeps its original access scope.
  var files=attachments&&auth.Can(a,"contract.attachment.read");
  records=records.Select(r=>files&&!r.OrderEvidence?r:r with{AttachmentId=null}).ToArray();
  return new(balance,ContractReceiptCalculator.Allocate(effective.Payments,balance.Received),records);
 }
 public static string[] Permissions(string operation,bool archived)=>operation switch{
  "reverse" when archived=>["contract.amount.read","contract.receipt.reverse","contract.archive"],
  "reverse"=>["contract.amount.read","contract.receipt.reverse"],
  "settle"=>["contract.amount.read","contract.archive"],
  "opening" or "record"=>["contract.amount.read","contract.receipt.write"],
  _=>throw new RuleViolation("回款操作无效。")
 };
 static async Task<ContractBalance?> Authorize(IWorkspace db,Actor a,SettlementTarget c,ContractReceiptInput input)
 {
  if(a.IsCustomer)throw new RuleViolation("客户账号不能登记回款。");
  var auth=c.Access;
  var balance=c.Order?.Balance??await db.ContractBalanceAsync(a.CompanyId,c.Id);
  auth.Require(a,c.IsOrder?SettlementTarget.Permissions(input.Operation,"receipt"):Permissions(input.Operation,balance?.Archived==true));
  if(input.AttachmentId.HasValue)auth.Require(a,c.Kind+".attachment.read");
  return balance;
 }
 internal static async Task<ReceiptChange> PreviewWithin(IWorkspace db,Actor a,ContractReceiptInput input)
 {
  var c=await SettlementTarget.Load(db,a,input.ContractId,input.OrderId);
  var balance=await Authorize(db,a,c,input);
  return await ValidateAmounts(db,a,c,input,balance);
 }
 static async Task<ReceiptChange> ValidateAmounts(IWorkspace db,Actor a,SettlementTarget c,ContractReceiptInput input,ContractBalance? balance)
 {
  BusinessExecutor.Version(c.Version,input.Version);
  if(balance is null)throw new RuleViolation("请先签署合同再登记回款。");
  if(balance.Gross is not decimal gross)throw new RuleViolation("合同金额未知，请先核实合同总额。");
  Rules.Length(input.Note,1000);Rules.Length(input.ReferenceNo,100);Rules.Length(input.Payer,160);
  var before=balance.Outstanding;
  var amount=input.Amount??0m;
  decimal? after;
  ContractReceipt? original=null;
  var review=balance.SettlementReviewRequired;
  if(input.Operation!="record"&&(input.ReceivedDate.HasValue||input.Method!=""||input.Payer!=""||input.ReferenceNo!=""))throw new RuleViolation("仅实际回款填写到账日期、付款方、方式与流水号。");
  if(input.Operation!="reverse"&&input.ReversalOf.HasValue)throw new RuleViolation("仅冲销时指定原记录。");
  if(input.Amount is decimal value&&(value<0||PricingCalculator.Round(value)!=value))throw new RuleViolation("金额须非负，最多两位小数。");
  switch(input.Operation){
   case "opening":
    if(before.HasValue)throw new RuleViolation("历史已收金额已确认，请勿重复登记。");
    if(!input.Amount.HasValue||amount>gross)throw new RuleViolation("请填写历史已收金额，不能小于 0 或超过单据总额。");
    after=gross-amount;break;
   case "record":
    if(!before.HasValue)throw new RuleViolation("请先确认历史已收金额，不含本次到账。此前没收过款就填 0。");
    if(amount<=0||amount>before)throw new RuleViolation("回款金额须为正数且不能超过未回款金额。");
    if(input.ReceivedDate is not DateOnly date||date>BusinessDate.Today||date.Year<2000)throw new RuleViolation("请填写有效且不晚于今天的到账日期。");
    if(input.Method is not ("银行转账" or "现金" or "其他"))throw new RuleViolation("请选择收款方式。");
    if(!string.IsNullOrWhiteSpace(input.ReferenceNo)&&(await db.ContractReceiptsAsync(a.CompanyId,c.Id,c.IsOrder)).Any(r=>!r.Reversed&&r.Kind=="record"&&r.ReferenceNo.Trim()==input.ReferenceNo.Trim()))throw new RuleViolation("已登记该流水号。");
    after=before-amount;break;
   case "settle":
    if(!review||!balance.Archived)throw new RuleViolation("该合同当前无需复核结清。");
    RequirePaid(balance);
    if(input.Amount.HasValue||input.AttachmentId.HasValue||input.Note!="")throw new RuleViolation("复核结清只需指定合同。");
    after=0;review=false;break;
   case "reverse":
    review|=balance.Archived;
    Rules.Required(input.Note,"冲销原因",1000);
    if(input.Amount.HasValue)throw new RuleViolation("冲销金额由原记录确定。");
    var records=await db.ContractReceiptsAsync(a.CompanyId,c.Id,c.IsOrder);
    original=records.SingleOrDefault(r=>r.Id==input.ReversalOf&&r.Kind!="reverse"&&!r.Reversed)??throw new RuleViolation("原回款不存在或已冲销。");
    if(original.Kind=="opening"&&records.Any(r=>r.Kind=="record"&&!r.Reversed))throw new RuleViolation("请先冲销后来登记的回款，再冲销历史已收金额。");
    amount=original.Amount;after=original.Kind=="opening"?null:before+amount;break;
   default:throw new RuleViolation("回款操作无效。");
  }
  string? evidence=null;
  if(input.AttachmentId is Guid fileId){
   var file=await db.AttachmentAsync(a.CompanyId,fileId);
   if(file is null||!c.Owns(file)||file.RemovedAt.HasValue||file.ReplacedById.HasValue)throw new RuleViolation("请选择当前单据的有效附件作为回款凭证。");
   evidence=file.Name;
  }
  return new(c.Number,c.Title,c.CustomerName,balance.Revision,gross,amount,before,after,evidence){
   Original=original,SettlementReviewRequired=review
  };
 }
 internal static async Task<Guid> SaveWithin(IWorkspace db,Actor a,ContractReceiptInput input,Guid key)
 {
  await db.LockSalesAsync(a.CompanyId);
  var c=await SettlementTarget.Load(db,a,input.ContractId,input.OrderId,true);
  var balance=await Authorize(db,a,c,input);
  return await BusinessExecutor.Once(db,a,c.Kind+".receipt."+input.Operation,key,input,async()=>{
   var change=await ValidateAmounts(db,a,c,input,balance);
   await db.SaveReceiptAsync(a,c,input,change);
   return c.Id;
  });
 }
 internal static async Task CheckAmount(IWorkspace db,Guid company,Guid id,decimal? amount)
 {
  var prior=await db.ContractBalanceAsync(company,id);
  if(prior?.Received is >0&&(amount is null||amount<prior.Received))throw new RuleViolation("合同总额不能低于有效已回款金额，请先核对回款。");
 }
 internal static async Task CheckArchive(IWorkspace db,Contract c,bool confirmed)
 {
  RequirePaid(await db.ContractBalanceAsync(c.CompanyId,c.Id));
  if(!confirmed)throw new RuleViolation("请明确确认合同款项已全部结清。");
 }
 static void RequirePaid(ContractBalance? balance)
 {
  if(balance?.Outstanding is null)throw new RuleViolation("请先核对合同总额，并确认历史已收金额。");
  if(balance.Outstanding!=0)throw new RuleViolation($"合同尚有 {balance.Outstanding:N2} 元未回款，请先核对回款。");
 }
}
