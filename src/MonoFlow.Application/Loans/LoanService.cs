using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class LoanService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 internal static async Task<Loan> Load(IWorkspace db,Actor a,Guid id)
 {
  var loan=await db.LoanAsync(a.CompanyId,id)??throw new RuleViolation("租借记录不存在或不可访问。");
  ResourceAuthorization.For("loan",loan.Access).Require(a,"loan.view");
  if(loan.ContractId is Guid contractId&&await db.ContractAsync(a.CompanyId,contractId,amounts:false) is {} contract&&ResourceAuthorization.For(contract).Can(a,"contract.view"))loan.ContractNumber=contract.Number;
  return loan;
 }
 public Task<PageResult<LoanPageItem>> PageAsync(LoanQuery q)=>run.Query((db,a)=>PageWithinAsync(db,[a],q));
 internal static async Task<PageResult<LoanPageItem>> PageWithinAsync(IWorkspace db,IReadOnlyList<Actor> audience,LoanQuery q)
 {
  q.Validate();if(audience.Count==0)throw new RuleViolation("没有可用的查看身份。");
  audience.RequireAll("loan.view");
  if(q.ContractId is Guid contractId)foreach(var viewer in audience)await ContractService.Load(db,viewer,contractId,includeAmounts:false);
  return await db.LoanPageAsync(audience,q);
 }
 public Task<bool> HasShipmentsAsync(Guid id)=>run.Query(async(db,a)=>{await Load(db,a,id);return await db.HasLoanShipmentsAsync(a.CompanyId,id);});
 public Task<Loan> GetAsync(Guid id)=>run.Query((db,a)=>Load(db,a,id));
 public Task<PageResult<PersonOption>> HandlerOptionsAsync(ListQuery q)=>run.Query((db,a)=>{a.Require("loan.write");q.Validate();return db.PeoplePageAsync(a.CompanyId,q);});
 public Task<PageResult<LoanProductOption>> ProductOptionsAsync(ListQuery q)=>run.Query((db,a)=>{a.Require("loan.write");q.Validate();return db.LoanProductPageAsync(a.CompanyId,q);});

 public Task<Guid> CreateAsync(LoanDraft input,Guid key)=>run.Write((db,a)=>CreateWithinAsync(db,a,input,key));
 internal static async Task<Guid> CreateWithinAsync(IWorkspace db,Actor a,LoanDraft input,Guid key)
 {
  a.Require("loan.write");
  // Validate a private copy: derived product and customer snapshots are not part of the request fingerprint.
  var submitted=Copy(input);
  return await BusinessExecutor.Once(db,a,"loan.create",key,Fingerprint(submitted),async()=>{
   var draft=await ValidateDraftWithinAsync(db,a,submitted,null);
   await db.CreateLoanAsync(a,draft);return draft.Id;
  });
 }
 public Task<Guid> UpdateAsync(LoanDraft input,Guid key)=>run.Write(async(db,a)=>{
  var initial=await Load(db,a,input.Id);await db.LockLoanAsync(a.CompanyId,initial.Id);var previous=await Load(db,a,input.Id);
  return await UpdateWithinAsync(db,a,input,previous,key);
 });
 internal static async Task<Guid> UpdateWithinAsync(IWorkspace db,Actor a,LoanDraft input,Loan previous,Guid key)
 {
  ResourceAuthorization.For("loan",previous.Access).Require(a,"loan.write");
  var submitted=Copy(input);
  return await BusinessExecutor.Once(db,a,"loan.update",key,Fingerprint(submitted),async()=>{
   var draft=await ValidateDraftWithinAsync(db,a,submitted,previous);
   await db.UpdateLoanAsync(a,draft,previous);return draft.Id;
  });
 }
 static LoanDraft Copy(LoanDraft input)=>JsonSerializer.Deserialize<LoanDraft>(JsonSerializer.Serialize(input))!;
 static object Fingerprint(LoanDraft input)=>new{input.Id,input.Version,input.Purpose,input.ContractId,input.CustomerId,input.HandlerId,input.LoanDate,input.DueDate,input.Borrower,input.Phone,input.Reason,input.Note,Lines=input.Lines.Select(l=>new{l.Id,l.ProductId,l.Quantity,Serials=l.Serials??[]})};
 public Task<Guid> ReturnAsync(LoanReturnCommand cmd)=>run.Write((db,a)=>ReturnWithinAsync(db,a,cmd));
 internal static async Task<Guid> ReturnWithinAsync(IWorkspace db,Actor a,LoanReturnCommand cmd)
 {
  var initial=await Load(db,a,cmd.LoanId);await db.LockLoanAsync(a.CompanyId,initial.Id);var loan=await Load(db,a,cmd.LoanId);
  ResourceAuthorization.For("loan",loan.Access).Require(a,"loan.return");
  return await BusinessExecutor.Once(db,a,"loan.return",cmd.Key,new{cmd.LoanId,cmd.Version,cmd.ReturnedOn,cmd.Note,Quantities=(cmd.Quantities??[]).OrderBy(x=>x.Key)},async()=>{
   var returned=await db.LoanReturnedQuantitiesAsync(a.CompanyId,loan.Id);var (quantities,status)=ValidateReturn(loan,cmd,returned);
   await db.ReturnLoanAsync(a,loan,cmd with{Quantities=quantities},status);return loan.Id;
  });
 }
 public Task<Guid> CloseAsync(LoanCloseCommand cmd)=>run.Write((db,a)=>CloseWithinAsync(db,a,cmd));
 internal static async Task<Guid> CloseWithinAsync(IWorkspace db,Actor a,LoanCloseCommand cmd)
 {
  var initial=await Load(db,a,cmd.LoanId);await db.LockLoanAsync(a.CompanyId,initial.Id);var loan=await Load(db,a,cmd.LoanId);
  ResourceAuthorization.For("loan",loan.Access).Require(a,"loan.return");
  return await BusinessExecutor.Once(db,a,"loan.close",cmd.Key,cmd,async()=>{
   ValidateClose(loan,cmd);await db.CloseLoanAsync(a,loan,cmd);return loan.Id;
  });
 }

 internal static async Task<LoanDraft> ValidateDraftWithinAsync(IWorkspace db,Actor a,LoanDraft input,Loan? existing)
 {
  var problems=new List<string>();input.Lines??=[];
  if(!LoanPurposes.Contains(input.Purpose))throw new RuleViolation("请选择借用或租用。");
  if(input.ContractId is Guid contractId){
   // 关联仅用于追溯，不传播合同金额/附件权限；已有关联且未改变时允许物流人员维护归还日期。
   var contract=await db.ContractAsync(a.CompanyId,contractId,amounts:false)??throw new RuleViolation("合同不存在或不可关联。");
   if(existing?.ContractId!=contractId||existing?.Purpose!=input.Purpose)ResourceAuthorization.For(contract).Require(a,"contract.view");
   if(contract.CustomerId!=input.CustomerId)throw new RuleViolation("租借记录与合同必须属于同一客户。");
   if(input.Purpose=="rental"&&contract.BusinessKind!="rental")throw new RuleViolation("租用记录请选择租赁合同。");
   if(existing?.ContractId!=contractId&&contract.Status is "cancelled" or "terminated")throw new RuleViolation("已取消或已终止合同不能新增租借关联。");
  }
  var customer=await CustomerActivityService.ReadCustomerWithinAsync(db,a,input.CustomerId);
  if(!customer.Active)problems.Add("客户已停用，不能登记租借。");
  if(input.HandlerId==Guid.Empty)input.HandlerId=a.Id;
  var people=await db.PeopleAsync(a.CompanyId,[input.HandlerId]);
  if(people.SingleOrDefault() is not {Active:true})problems.Add("经办人须为本公司启用账号。");
  if(existing is null){if(input.Version!=0)throw new RuleViolation("租借记录不存在。");if(input.Id==Guid.Empty)throw new RuleViolation("租借标识无效。");}
  else
  {
   BusinessExecutor.Version(existing.Version,input.Version);BusinessExecutor.State(existing.Status,LoanStatuses.Open);
   if(input.CustomerId!=existing.CustomerId)problems.Add("不能更换租借客户。");
   if(input.LoanDate!=existing.LoanDate)problems.Add("不能修改借出日期。");
  }
  if(input.LoanDate.Year<2000||input.LoanDate>BusinessDate.Today)problems.Add("借出日期须为 2000 年以后且不晚于今天。");
  if(input.DueDate<input.LoanDate)problems.Add("应还日期不能早于借出日期。");
  input.Reason=Rules.Required(input.Reason,"租借事由",1000,problems);
  Rules.Length(input.Borrower,80,problems,"租借人");Rules.Length(input.Phone,50,problems,"联系电话");Rules.Length(input.Note,1000,problems,"备注");
  if(input.Lines.Count is <1 or >100)problems.Add("请填写 1～100 行租借明细。");
  var products=new HashSet<Guid>();var lineIds=new HashSet<Guid>();var serials=new Dictionary<string,Guid>(StringComparer.OrdinalIgnoreCase);
  for(var index=0;index<input.Lines.Count;index++)
  {
   var line=input.Lines[index];var at=$"第 {index+1} 行";
   if(line.ProductId==Guid.Empty||!products.Add(line.ProductId))problems.Add(at+"产品无效或重复。");
   if(line.Id==Guid.Empty)line.Id=Guid.NewGuid();
   if(!lineIds.Add(line.Id))problems.Add(at+"明细标识重复。");
   var product=await db.ProductAsync(a.CompanyId,line.ProductId,false);
   if(product is null){problems.Add(at+"产品不存在。");continue;}
   if(product.Kind!=ProductKinds.Goods)problems.Add(at+"只能登记实物产品。");
   if(!QuantityRules.Valid(line.Quantity,product.Unit))problems.Add(at+"数量须符合单位精度。");
   line.ProductCode=product.Code;line.ProductName=product.Name;line.Unit=product.Unit;
   line.Serials=(line.Serials??[]).Select(x=>(x??"").Trim()).Where(x=>x.Length>0).ToList();
   if(line.Serials.Count>line.Quantity)problems.Add(at+"序列号数量不能超过租借数量。");
   foreach(var serial in line.Serials)
   {
    if(serial.Length>80){problems.Add(at+"序列号超过 80 个字符。");continue;}
    if(!serials.TryAdd(serial,line.ProductId))problems.Add($"序列号 {serial} 重复。");
   }
  }
  if(existing is not null&&(existing.Returns.Count>0||await db.HasLoanShipmentsAsync(a.CompanyId,existing.Id))&&!SameLines(existing,input.Lines))
   problems.Add("已有归还或发货记录，不能修改租借明细。");
  if(problems.Count>0)throw new RuleViolation(string.Join("",problems));
  input.CustomerName=customer.Name;return input;
 }
 static bool SameLines(Loan existing,IReadOnlyList<LoanLineDraft> input)
 {
  if(input.Count!=existing.Lines.Count)return false;
  foreach(var line in existing.Lines)
  {
   var match=input.SingleOrDefault(x=>x.Id==line.Id);
   if(match is null||match.ProductId!=line.ProductId||match.Quantity!=line.Quantity)return false;
   var serials=line.Serials.OrderBy(x=>x.Position).Select(x=>x.Serial).ToArray();
   if(!serials.SequenceEqual((match.Serials??[]).Where(x=>!string.IsNullOrWhiteSpace(x)),StringComparer.OrdinalIgnoreCase))return false;
  }
  return true;
 }
 static (Dictionary<Guid,decimal> Quantities,string Status) ValidateReturn(Loan loan,LoanReturnCommand cmd,Dictionary<Guid,decimal> returned)
 {
  BusinessExecutor.Version(loan.Version,cmd.Version);BusinessExecutor.State(loan.Status,LoanStatuses.Open);
  if(cmd.ReturnedOn<loan.LoanDate||cmd.ReturnedOn>BusinessDate.Today)throw new RuleViolation("归还日期须在借出日期与今天之间。");
  Rules.Length(cmd.Note,1000);
  var quantities=(cmd.Quantities??[]).Where(x=>x.Value!=0).ToDictionary(x=>x.Key,x=>x.Value);
  if(quantities.Count is <1 or >100)throw new RuleViolation("请填写 1～100 行本次归还数量。");
  foreach(var x in quantities)
  {
   var line=loan.Lines.SingleOrDefault(l=>l.Id==x.Key)??throw new RuleViolation("归还明细不属于该租借记录。");
   var left=line.Quantity-returned.GetValueOrDefault(line.Id);
   if(!QuantityRules.Valid(x.Value,line.Unit)||x.Value>left)throw new RuleViolation("本次归还数量须符合单位精度，且不能超过未还数量。");
  }
  var status=loan.Lines.All(l=>l.Quantity-returned.GetValueOrDefault(l.Id)-quantities.GetValueOrDefault(l.Id)<=0)?LoanStatuses.Returned:LoanStatuses.Open;
  return (quantities,status);
 }
 static void ValidateClose(Loan loan,LoanCloseCommand cmd)
 {
  BusinessExecutor.Version(loan.Version,cmd.Version);BusinessExecutor.State(loan.Status,LoanStatuses.Open);
  Rules.Required(cmd.Reason,"结束原因",1000);
  if(cmd.Date<loan.LoanDate||cmd.Date>BusinessDate.Today)throw new RuleViolation("结束日期须在借出日期与今天之间。");
  if(loan.Lines.All(l=>l.Outstanding<=0))throw new RuleViolation("该租借已全部归还，无需结束。");
 }

 internal static async Task<AgentLoanPreview> PrepareCreatePreviewAsync(IWorkspace db,Actor executor,LoanDraft input)
 {
  var draft=await ValidateDraftWithinAsync(db,executor,input,null);
  var customer=await db.CustomerAsync(executor.CompanyId,draft.CustomerId)??throw new RuleViolation("客户不存在或不可访问。");
  var handler=(await db.PeopleAsync(executor.CompanyId,[draft.HandlerId])).SingleOrDefault()??throw new RuleViolation("经办人不存在。");
  var lines=draft.Lines.Select((l,index)=>new AgentLoanPreviewLine(l.Id,index+1,l.ProductId,l.ProductCode,l.ProductName,l.Unit,l.Quantity,0,l.Quantity,0,l.Serials.ToArray())).ToArray();
  return new("create",draft.Id,"",customer.Id,customer.Code,customer.Name,handler.Id,handler.Name,executor.Id,executor.Name,draft.LoanDate,draft.DueDate,draft.Borrower,draft.Phone,draft.Reason,draft.Note,LoanStatuses.Open,LoanStatuses.Open,lines){Purpose=draft.Purpose,ContractId=draft.ContractId,ContractNumber=draft.ContractId is Guid contractId?(await db.ContractAsync(executor.CompanyId,contractId,amounts:false))!.Number:""};
 }
 internal static async Task<AgentLoanPreview> PrepareReturnPreviewAsync(IWorkspace db,Actor executor,LoanReturnCommand cmd)
 {
  var loan=await Load(db,executor,cmd.LoanId);ResourceAuthorization.For("loan",loan.Access).Require(executor,"loan.return");
  var returned=await db.LoanReturnedQuantitiesAsync(executor.CompanyId,loan.Id);var (quantities,status)=ValidateReturn(loan,cmd,returned);
  var customer=await db.CustomerAsync(executor.CompanyId,loan.CustomerId)??throw new RuleViolation("客户不存在或不可访问。");
  var handler=(await db.PeopleAsync(executor.CompanyId,[loan.HandlerId])).SingleOrDefault()??throw new RuleViolation("经办人不存在。");
  var lines=loan.Lines.OrderBy(l=>l.Position).Select(l=>new AgentLoanPreviewLine(l.Id,l.Position,l.ProductId,l.ProductCode,l.ProductName,l.Unit,l.Quantity,l.Returned,l.Outstanding-quantities.GetValueOrDefault(l.Id),quantities.GetValueOrDefault(l.Id),l.Serials.OrderBy(x=>x.Position).Select(x=>x.Serial).ToArray())).ToArray();
  return new("return",loan.Id,loan.Number,customer.Id,customer.Code,customer.Name,handler.Id,handler.Name,executor.Id,executor.Name,loan.LoanDate,loan.DueDate,loan.Borrower,loan.Phone,loan.Reason,loan.Note,loan.Status,status,lines){Purpose=loan.Purpose};
 }
 internal static async Task<AgentLoanPreview> PrepareClosePreviewAsync(IWorkspace db,Actor executor,LoanCloseCommand cmd)
 {
  var loan=await Load(db,executor,cmd.LoanId);ResourceAuthorization.For("loan",loan.Access).Require(executor,"loan.return");ValidateClose(loan,cmd);
  var customer=await db.CustomerAsync(executor.CompanyId,loan.CustomerId)??throw new RuleViolation("客户不存在或不可访问。");
  var handler=(await db.PeopleAsync(executor.CompanyId,[loan.HandlerId])).SingleOrDefault()??throw new RuleViolation("经办人不存在。");
  var lines=loan.Lines.OrderBy(l=>l.Position).Select(l=>new AgentLoanPreviewLine(l.Id,l.Position,l.ProductId,l.ProductCode,l.ProductName,l.Unit,l.Quantity,l.Returned,l.Outstanding,0,l.Serials.OrderBy(x=>x.Position).Select(x=>x.Serial).ToArray())).ToArray();
  return new("close",loan.Id,loan.Number,customer.Id,customer.Code,customer.Name,handler.Id,handler.Name,executor.Id,executor.Name,loan.LoanDate,loan.DueDate,loan.Borrower,loan.Phone,loan.Reason,loan.Note,loan.Status,LoanStatuses.Closed,lines){Purpose=loan.Purpose};
 }
}
