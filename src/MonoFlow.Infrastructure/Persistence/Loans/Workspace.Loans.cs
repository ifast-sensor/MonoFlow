using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 const string LoanPageSelect="""
 l.id,l.purpose,l.number,l.customer_id,l.customer_name,l.loan_date,l.due_date,l.borrower,l.status,l.version,l.handler_user_id AS handler_id,u.name AS handler_name,
 ARRAY(SELECT i.product_name FROM loan_items i WHERE i.company_id=l.company_id AND i.loan_id=l.id ORDER BY i.position,i.id) AS product_names,
 (SELECT count(*) FROM loan_items i WHERE i.company_id=l.company_id AND i.loan_id=l.id) AS line_count,
 coalesce((SELECT string_agg(g.quantity::text||' '||g.unit,' · ' ORDER BY g.unit) FROM (SELECT i.unit,sum(i.quantity) AS quantity FROM loan_items i WHERE i.company_id=l.company_id AND i.loan_id=l.id GROUP BY i.unit) g),'') AS quantity_summary,
 coalesce((SELECT string_agg(g.quantity::text||' '||g.unit,' · ' ORDER BY g.unit) FROM (SELECT i.unit,sum(i.quantity-coalesce((SELECT sum(r.quantity) FROM loan_returns r WHERE r.company_id=i.company_id AND r.loan_item_id=i.id),0)) AS quantity FROM loan_items i WHERE i.company_id=l.company_id AND i.loan_id=l.id GROUP BY i.unit HAVING sum(i.quantity-coalesce((SELECT sum(r.quantity) FROM loan_returns r WHERE r.company_id=i.company_id AND r.loan_item_id=i.id),0))>0) g),'') AS outstanding_summary,
 (l.status='open' AND l.due_date<@Today) AS overdue
 """;
 const string LoanHeaderSelect="""
 l.id,l.purpose,l.contract_id,l.company_id,l.customer_id,l.customer_name,l.number,l.numbering_date,l.loan_date,l.due_date,l.borrower,l.phone,l.reason,l.note,l.status,l.closed_date,l.closed_reason,l.handler_user_id AS handler_id,l.version,l.created_at,
 u.name AS handler_name,cu.name AS created_by_name
 """;
 // Every audience member's loan scope is applied before count and pagination.
 static string LoanAccess(IReadOnlyList<Actor> audience,DynamicParameters args)
 {
  var clauses=new List<string>();
  for(var i=0;i<audience.Count;i++)
  {
   var actor=audience[i];if(actor.IsCustomer||actor.CompanyId!=audience[0].CompanyId)return "false";
   var key="viewer"+i;args.Add(key,actor.Id);
   clauses.Add(AccessSql(actor,"loan.view","l",false,"loan","handler_user_id").Replace("@Id","@"+key));
  }
  return audience.Count==0?"false":string.Join(" AND ",clauses);
 }
 public async Task<Loan?> LoanAsync(Guid company,Guid id)
 {
  var loan=await One<Loan>($"SELECT {LoanHeaderSelect} FROM loans l JOIN users u ON l.deleted_at IS NULL AND u.company_id=l.company_id AND u.id=l.handler_user_id JOIN users cu ON cu.company_id=l.company_id AND cu.id=l.created_by WHERE l.company_id=@company AND l.id=@id",new{company,id});
  if(loan is null)return null;
  loan.Lines=(await Query<LoanLine>("SELECT i.id,i.loan_id,i.position,i.product_id,i.product_code,i.product_name,i.unit,i.quantity,coalesce((SELECT sum(r.quantity) FROM loan_returns r WHERE r.company_id=i.company_id AND r.loan_item_id=i.id),0) AS returned FROM loan_items i WHERE i.company_id=@company AND i.loan_id=@id ORDER BY i.position",new{company,id})).ToList();
  var serials=await Query<LoanSerial>("SELECT s.id,s.loan_item_id,s.position,s.serial FROM loan_item_serials s WHERE s.company_id=@company AND s.loan_id=@id ORDER BY s.loan_item_id,s.position",new{company,id});
  foreach(var line in loan.Lines)line.Serials=serials.Where(x=>x.LoanItemId==line.Id).ToList();
  loan.Returns=(await Query<LoanReturn>("SELECT r.id,r.loan_id,r.loan_item_id,r.quantity,r.returned_on,r.note,r.created_at,u.name AS actor,i.position,i.product_code,i.product_name,i.unit FROM loan_returns r JOIN users u ON u.company_id=r.company_id AND u.id=r.created_by JOIN loan_items i ON i.company_id=r.company_id AND i.id=r.loan_item_id WHERE r.company_id=@company AND r.loan_id=@id ORDER BY r.returned_on DESC,r.created_at DESC,r.id",new{company,id})).ToList();
  return loan;
 }
 public Task<PageResult<LoanPageItem>> LoanPageAsync(IReadOnlyList<Actor> audience,LoanQuery q)
 {
  var args=new DynamicParameters(new{CompanyId=audience[0].CompanyId,Today=BusinessDate.Today,q.CustomerId,q.ContractId,q.Purpose,q.Status,q.DueThrough,q.Search,pattern=Pattern(q.Search)});
  var allowed=LoanAccess(audience,args);
  const string where="""
   l.company_id=@CompanyId AND (@Status='all' OR (@Status='open' AND l.status='open') OR (@Status='overdue' AND l.status='open' AND l.due_date<@Today) OR (@Status='returned' AND l.status='returned') OR (@Status='closed' AND l.status='closed'))
   AND (@ContractId::uuid IS NULL OR l.contract_id=@ContractId) AND (@Purpose='all' OR l.purpose=@Purpose)
   AND (@CustomerId::uuid IS NULL OR l.customer_id=@CustomerId)
   AND (@DueThrough::date IS NULL OR (l.status='open' AND l.due_date<=@DueThrough))
   AND (@Search='' OR l.number ILIKE @pattern ESCAPE '!' OR l.customer_name ILIKE @pattern ESCAPE '!' OR l.borrower ILIKE @pattern ESCAPE '!' OR EXISTS(SELECT 1 FROM loan_items i WHERE i.company_id=l.company_id AND i.loan_id=l.id AND (i.product_code ILIKE @pattern ESCAPE '!' OR i.product_name ILIKE @pattern ESCAPE '!')))
   """;
  var order="CASE WHEN l.status='open' AND l.due_date<@Today THEN 0 WHEN l.status='open' THEN 1 ELSE 2 END,l.due_date,l.updated_at DESC,l.id";
  return PageAsync<LoanPageItem>(LoanPageSelect,"FROM loans l JOIN users u ON l.deleted_at IS NULL AND u.company_id=l.company_id AND u.id=l.handler_user_id",where+" AND "+allowed,order,args,q);
 }
 public Task<PageResult<LoanProductOption>> LoanProductPageAsync(Guid company,ListQuery q)=>PageAsync<LoanProductOption>("id,code,name,unit","FROM products","company_id=@company AND active AND kind='goods' AND (@Search='' OR code ILIKE @pattern ESCAPE '!' OR name ILIKE @pattern ESCAPE '!')","name,id",new{company,q.Search,pattern=Pattern(q.Search)},q);
 public async Task CreateLoanAsync(Actor a,LoanDraft input)
 {
  var number=await Number(a,input.Id,"LO",input.LoanDate);
  await Execute("INSERT INTO loans(id,purpose,contract_id,company_id,customer_id,customer_name,number,numbering_date,loan_date,due_date,borrower,phone,reason,note,status,handler_user_id,created_by,updated_by) VALUES(@Id,@Purpose,@ContractId,@CompanyId,@CustomerId,@CustomerName,@number,@LoanDate,@LoanDate,@DueDate,@Borrower,@Phone,@Reason,@Note,'open',@HandlerId,@by,@by)",new{a.CompanyId,input.Id,input.Purpose,input.ContractId,input.CustomerId,input.CustomerName,number,input.LoanDate,input.DueDate,input.Borrower,input.Phone,input.Reason,input.Note,input.HandlerId,by=a.Id});
  await InsertLoanLines(a,input);
  await Audit(a,"loan.create",input.Id,JsonSerializer.Serialize(new{input.Purpose,input.ContractId,customerId=input.CustomerId,handlerId=input.HandlerId,lines=input.Lines.Select(l=>new{l.Id,l.ProductId,l.Quantity,serials=l.Serials}),version=1}));
 }
 public async Task UpdateLoanAsync(Actor a,LoanDraft input,Loan previous)
 {
  Changed(await Execute("UPDATE loans SET purpose=@Purpose,contract_id=@ContractId,handler_user_id=@HandlerId,due_date=@DueDate,borrower=@Borrower,phone=@Phone,reason=@Reason,note=@Note,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND status='open'",new{a.CompanyId,input.Id,input.Version,input.Purpose,input.ContractId,input.HandlerId,input.DueDate,input.Borrower,input.Phone,input.Reason,input.Note,by=a.Id}));
  if(previous.Returns.Count==0&&!await HasLoanShipmentsAsync(a.CompanyId,previous.Id))
  {
   await Execute("DELETE FROM loan_items WHERE company_id=@CompanyId AND loan_id=@Id",new{a.CompanyId,input.Id});
   await InsertLoanLines(a,input);
  }
  var action=input.HandlerId!=previous.HandlerId?"loan.assign":"loan.update";
  object? lines=previous.Returns.Count==0?input.Lines.Select(l=>new{l.Id,l.ProductId,l.Quantity,serials=l.Serials}).ToArray():null;
  await Audit(a,action,input.Id,JsonSerializer.Serialize(new{input.Purpose,input.ContractId,handlerId=input.HandlerId,dueDate=input.DueDate,borrower=input.Borrower,phone=input.Phone,reasonRecorded=input.Reason.Length>0,noteRecorded=input.Note.Length>0,lines,version=input.Version+1}));
 }
 async Task InsertLoanLines(Actor a,LoanDraft input)
 {
  for(var index=0;index<input.Lines.Count;index++)
  {
   var line=input.Lines[index];
   await Execute("INSERT INTO loan_items(id,company_id,loan_id,position,product_id,product_code,product_name,unit,quantity) VALUES(@LineId,@CompanyId,@LoanId,@position,@ProductId,@ProductCode,@ProductName,@Unit,@Quantity)",new{LineId=line.Id,a.CompanyId,LoanId=input.Id,position=index+1,line.ProductId,line.ProductCode,line.ProductName,line.Unit,line.Quantity});
   for(var serial=0;serial<line.Serials.Count;serial++)await Execute("INSERT INTO loan_item_serials(id,company_id,loan_id,loan_item_id,position,serial) VALUES(@id,@CompanyId,@LoanId,@LineId,@position,@serial)",new{id=Guid.NewGuid(),a.CompanyId,LoanId=input.Id,LineId=line.Id,position=serial+1,serial=line.Serials[serial]});
  }
 }
 public async Task LockLoanAsync(Guid company,Guid id){if(await One<Guid?>("SELECT id FROM loans WHERE company_id=@company AND id=@id FOR UPDATE",new{company,id}) is null)throw new RuleViolation("租借记录不存在。");}
 public async Task ReturnLoanAsync(Actor a,Loan loan,LoanReturnCommand command,string status)
 {
  Changed(await Execute("UPDATE loans SET status=@status,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND status='open'",new{a.CompanyId,loan.Id,loan.Version,status,by=a.Id}));
  foreach(var line in command.Quantities)await Execute("INSERT INTO loan_returns(id,company_id,loan_id,loan_item_id,quantity,returned_on,note,created_by) VALUES(@id,@CompanyId,@loan,@line,@quantity,@ReturnedOn,@Note,@by)",new{id=Guid.NewGuid(),a.CompanyId,loan=loan.Id,line=line.Key,quantity=line.Value,command.ReturnedOn,command.Note,by=a.Id});
  await Audit(a,"loan.return",loan.Id,JsonSerializer.Serialize(new{returnedOn=command.ReturnedOn,noteRecorded=(command.Note??"").Length>0,quantities=command.Quantities.OrderBy(x=>x.Key),version=loan.Version+1,status}));
 }
 public async Task CloseLoanAsync(Actor a,Loan loan,LoanCloseCommand command)
 {
  Changed(await Execute("UPDATE loans SET status='closed',closed_date=@Date,closed_reason=@Reason,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND status='open'",new{a.CompanyId,loan.Id,loan.Version,command.Date,command.Reason,by=a.Id}));
  await Audit(a,"loan.close",loan.Id,JsonSerializer.Serialize(new{command.Date,reasonRecorded=true,version=loan.Version+1}));
 }
 public async Task<Dictionary<Guid,decimal>> LoanReturnedQuantitiesAsync(Guid company,Guid loan)=>(await Query<ReturnedLine>("SELECT loan_item_id id,sum(quantity) quantity FROM loan_returns WHERE company_id=@company AND loan_id=@loan GROUP BY loan_item_id",new{company,loan})).ToDictionary(x=>x.Id,x=>x.Quantity);
}
