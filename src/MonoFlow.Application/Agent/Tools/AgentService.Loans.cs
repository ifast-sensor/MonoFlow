using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddLoanTools(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("loan.view"))return;
  static AgentTool Tool(string name,string description,string schema)=>new(name,description,JsonDocument.Parse(schema).RootElement.Clone());
  tools.Add(Tool("search_loans","用于查询租借台账，可按单号、客户、租借人或产品搜索并按状态筛选。返回 id、单号、客户、日期、租借人、经办人、数量汇总、逾期和版本。只读；归还或结束租借前须 get_loan。", """
  {"type":"object","additionalProperties":false,"properties":{"purpose":{"type":"string","enum":["all","borrow","rental"]},"contractId":{"type":"string","format":"uuid","description":"可选关联的合同 id，查询须有该合同查看权限"},"search":{"type":"string","maxLength":100,"description":"可选：单号、客户、租借人或产品名称/编码；浏览全部时省略"},"status":{"type":"string","enum":["all","open","overdue","returned","closed"],"description":"省略视为 all"},"page":{"type":"integer","minimum":1,"maximum":1000000,"description":"页码，默认 1"}},"required":[]}
  """));
  tools.Add(Tool("get_loan","读取租借记录当前详情：客户、经办人、日期、租借人、事由、明细行（含未还数量、序列号）、归还记录和版本。准备归还或结束租借前必须调用；行 id 和版本只能取自这里。", """
  {"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","format":"uuid","description":"逐字复制 search_loans 的租借记录 id"}},"required":["id"]}
  """));
  if(a.Has(DocumentCorrectionService.Permission("loan"))){
   var schema=JsonNode.Parse("""{"type":"object","additionalProperties":false,"properties":{"loanId":{"type":"string","format":"uuid"},"changes":{"type":"object","additionalProperties":false,"minProperties":1,"properties":{}}},"required":["loanId","changes","correction","reason"]}""")!;
   AddDocumentCorrectionSchema(schema,"loan");
   tools.Add(new("prepare_loan_update","纠正租借台账的日期、产品与数量录入，先 get_loan；不登记实际归还、不结束租借。"+DocumentCorrectionHelp,JsonSerializer.SerializeToElement(schema)));
  }
  if(a.Has("loan.write")&&a.Has("customer.view")&&a.Has("product.view"))tools.Add(Tool("prepare_loan","准备借用或租用登记确认卡，不写台账。purpose=borrow（默认借用）或 rental（租用）；contractId 可关联已查询的同客户合同，租用关联的须为租赁合同。只记录交出和归还，不自动计租金。客户先 search_customers，产品先 search_products（仅实物），经办人先 search_people；省略 handlerId 默认本次准备人；其他成员确认不自动更换经办人。借出日期不晚于今天，应还日期不早于借出日期。序列号可选且不超过租借数量；不补造电话、租借人或序列号。", """
  {"type":"object","additionalProperties":false,"properties":{"purpose":{"type":"string","enum":["borrow","rental"]},"contractId":{"type":"string","format":"uuid","description":"可选关联的合同 id，来自 get_contract/search_contracts 或组合前项归档结果；租用须为同客户租赁合同"},"customerId":{"type":"string","format":"uuid","description":"逐字复制 search_customers 的客户 id"},"handlerId":{"type":"string","format":"uuid","description":"可选经办人 id，取自 search_people；省略默认本次准备人"},"loanDate":{"type":"string","description":"借出日期 yyyy-MM-dd，不晚于今天"},"dueDate":{"type":"string","description":"应还日期 yyyy-MM-dd，不早于借出日期"},"borrower":{"type":"string","maxLength":80,"description":"可选租借人姓名"},"phone":{"type":"string","maxLength":50,"description":"可选联系电话"},"reason":{"type":"string","minLength":1,"maxLength":1000,"description":"租借事由，来自用户说明或相关原件，不自行推测"},"note":{"type":"string","maxLength":1000,"description":"可选备注"},"lines":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"object","additionalProperties":false,"properties":{"productId":{"type":"string","format":"uuid","description":"逐字复制 search_products 的实物产品 id"},"quantity":{"type":"number","exclusiveMinimum":0,"description":"租借数量，须符合产品单位精度"},"serials":{"type":"array","maxItems":1000,"items":{"type":"string","maxLength":80},"description":"可选序列号，每台一个，不超过租借数量"}},"required":["productId","quantity"]}}},"required":["customerId","loanDate","dueDate","reason","lines"]}
  """));
  if(a.Has("loan.return"))
  {
   tools.Add(Tool("prepare_loan_return","准备登记归还确认卡；只登记数量，不恢复库存或订单交付。先 get_loan，行 id 取自返回值，版本由服务端核对；数量符合单位精度且不超过未还数量。归还日期在借出日期与今天之间。只预览。", """
   {"type":"object","additionalProperties":false,"properties":{"loanId":{"type":"string","format":"uuid","description":"逐字复制 get_loan 的租借记录 id"},"returnedOn":{"type":"string","description":"归还日期 yyyy-MM-dd，在借出日期与今天之间"},"note":{"type":"string","maxLength":1000,"description":"可选归还说明"},"quantities":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"object","additionalProperties":false,"properties":{"lineId":{"type":"string","format":"uuid","description":"逐字复制 get_loan 的 lines[].id"},"quantity":{"type":"number","exclusiveMinimum":0,"description":"归还数量，不超过未还数量并符合单位精度"}},"required":["lineId","quantity"]},"description":"只列实际归还的明细行，每行一次"}},"required":["loanId","returnedOn","quantities"]}
   """));
   tools.Add(Tool("prepare_loan_close","准备结束租借确认卡。未还数量保留且不能再登记归还；先 get_loan 并说明原因。结束日期在借出日期与今天之间。只预览。", """
   {"type":"object","additionalProperties":false,"properties":{"loanId":{"type":"string","format":"uuid","description":"逐字复制 get_loan 的租借记录 id"},"date":{"type":"string","description":"结束日期 yyyy-MM-dd，在借出日期与今天之间"},"reason":{"type":"string","minLength":1,"maxLength":1000,"description":"结束原因，须来自用户说明"}},"required":["loanId","date","reason"]}
   """));
  }
 }
 static async Task<(string Text,bool Prepared)> QueryLoans(IWorkspace db,Actor a,Guid conversation,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard,bool save)
 {
  CheckOptional(args,[],"search","status","page","purpose","contractId");
  var search="";JsonElement searchNode=default;
  if(args.TryGetProperty("search",out var node)){searchNode=node;search=ReadText(node,"$.search").Trim();}
  if(search.Length>100)throw ArgumentError("$.search","不超过 100 字的查询词；浏览全部时省略",searchNode);
  var status=args.TryGetProperty("status",out var statusNode)?ReadText(statusNode,"$.status"):"all";
  var query=new LoanQuery{Search=search,Status=status,PageSize=10,Purpose=args.TryGetProperty("purpose",out var purpose)?ReadText(purpose,"$.purpose"):"all",ContractId=args.TryGetProperty("contractId",out var contract)?ReadReference(contract,"$.contractId"):null};
  if(args.TryGetProperty("page",out var pageNode)){var page=ReadInteger(pageNode,"$.page");if(page is <1 or >1000000)throw ArgumentError("$.page","1～1000000 的整数",pageNode);query.Page=(int)page;}
  var result=await LoanService.PageWithinAsync(db,audience,query);
  foreach(var item in result.Items)guard.LoanEdits[item.Id]=item.Version;
  if(save)await db.UpdateAgentGuardAsync(a,conversation,guard);
  return(JsonSerializer.Serialize(new
  {
   total=result.Total,page=result.Page,pageSize=result.PageSize,
   items=result.Items.Select(x=>new{x.Purpose,x.Id,x.Number,x.CustomerId,x.CustomerName,x.LoanDate,x.DueDate,x.Status,x.Borrower,x.HandlerName,x.QuantitySummary,x.OutstandingSummary,x.Overdue,x.Version}),
   guidance="租借记录用于借用或租用设备的交出和归还，不占用库存，也不影响订单交付。归还或结束租借前须 get_loan 读取当前明细和版本。"
  },ContextJson),false);
 }
 static async Task<(string Text,bool Prepared)> GetLoan(IWorkspace db,Actor a,Guid conversation,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard,bool save)
 {
  CheckObject(args,"id");var id=ReadReference(args.GetProperty("id"),"$.id");
  var loan=await LoanService.Load(db,a,id);ResourceAuthorization.For("loan",loan.Access).RequireAll(audience);
  if(loan.ContractId is Guid contractId&&await db.ContractAsync(a.CompanyId,contractId,amounts:false) is {} contract&&!ResourceAuthorization.For(contract).CanAll(audience))loan.ContractNumber="";
  guard.LoanEdits[id]=loan.Version;RememberCorrectionVersion(guard,"loan",id,loan.Version);if(save)await db.UpdateAgentGuardAsync(a,conversation,guard);
  return(JsonSerializer.Serialize(new
  {
   recordingCorrection=new{tool="prepare_loan_update",correction=true,requiresReason=true,requiresUserConfirmation=true,requiredPermission=DocumentCorrectionService.Permission("loan")},loan.Purpose,contractId=loan.ContractNumber.Length>0?loan.ContractId:null,contractNumber=loan.ContractNumber,loan.Id,loan.Number,loan.CustomerId,loan.CustomerName,loan.LoanDate,loan.DueDate,loan.Borrower,loan.Phone,loan.Reason,loan.Note,loan.Status,loan.ClosedDate,loan.ClosedReason,loan.HandlerId,loan.HandlerName,loan.Version,overdue=loan.IsOverdue,
   lines=loan.Lines.OrderBy(x=>x.Position).Select(x=>new{x.Id,x.Position,x.ProductId,x.ProductCode,x.ProductName,x.Unit,x.Quantity,x.Returned,x.Outstanding,serials=x.Serials.OrderBy(s=>s.Position).Select(s=>s.Serial)}),
   returns=loan.Returns.Select(x=>new{x.Id,x.ReturnedOn,x.ProductName,x.Unit,x.Quantity,x.Note,x.Actor,x.CreatedAt}),
   guidance="准备归还时 quantities[].lineId 必须使用 lines[].id；结束租借会保留未还数量。记录变化后须重新读取。"
  },ContextJson),false);
 }
 static async Task<(string Text,bool Prepared)> PrepareLoan(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["customerId","loanDate","dueDate","reason","lines"],"handlerId","borrower","phone","note","purpose","contractId");
  var customerId=ReadReference(args.GetProperty("customerId"),"$.customerId");
  if(!guard.Customers.Contains(customerId))throw new RuleViolation("请先搜索并选择真实客户，再准备租借登记。");
  var handlerId=executor.Id;
  if(args.TryGetProperty("handlerId",out var handlerNode)&&handlerNode.ValueKind!=JsonValueKind.Null){handlerId=ReadReference(handlerNode,"$.handlerId");if(handlerId!=executor.Id&&!guard.People.Contains(handlerId))throw new RuleViolation("请先搜索并选择经办人，再准备租借登记。");}
  var batch=args.GetProperty("lines");if(batch.ValueKind!=JsonValueKind.Array||batch.GetArrayLength() is <1 or >100)throw ArgumentError("$.lines","1～100 行的租借明细数组",batch);
  var lines=new List<LoanLineDraft>();var position=0;
  foreach(var line in batch.EnumerateArray())
  {
   var path=$"$.lines[{position++}]";CheckOptional(line,["productId","quantity"],"serials");
   var productId=ReadReference(line.GetProperty("productId"),path+".productId");
   if(!guard.Products.Contains(productId))throw new RuleViolation("请先搜索并选择真实产品，再准备租借明细。");
   var serials=new List<string>();
   if(line.TryGetProperty("serials",out var serialNodes)){if(serialNodes.ValueKind!=JsonValueKind.Array)throw ArgumentError(path+".serials","字符串数组",serialNodes);var serialIndex=0;foreach(var serial in serialNodes.EnumerateArray())serials.Add(ReadText(serial,$"{path}.serials[{serialIndex++}]").Trim());}
   lines.Add(new LoanLineDraft{Id=Guid.NewGuid(),ProductId=productId,Quantity=ReadNumber(line.GetProperty("quantity"),path+".quantity"),Serials=serials});
  }
  executor.Require("loan.write");
  var draft=new LoanDraft{Purpose=args.TryGetProperty("purpose",out var purpose)?ReadText(purpose,"$.purpose"):"borrow",ContractId=args.TryGetProperty("contractId",out var contract)?ReadReference(contract,"$.contractId"):null,Id=Guid.NewGuid(),CustomerId=customerId,HandlerId=handlerId,LoanDate=ReadDate(args.GetProperty("loanDate"),"$.loanDate"),DueDate=ReadDate(args.GetProperty("dueDate"),"$.dueDate"),Borrower=args.TryGetProperty("borrower",out var borrower)?ReadText(borrower,"$.borrower"):"",Phone=args.TryGetProperty("phone",out var phone)?ReadText(phone,"$.phone"):"",Reason=ReadText(args.GetProperty("reason"),"$.reason"),Note=args.TryGetProperty("note",out var note)?ReadText(note,"$.note"):"",Lines=lines};
  if(draft.ContractId is Guid contractId){if(!guard.Documents.Any(d=>d.Kind=="contract"&&d.Id==contractId))throw new RuleViolation("请先查询并核对关联合同。");foreach(var viewer in audience)await ContractService.Load(db,viewer,contractId,includeAmounts:false);}
  var preview=await LoanService.PrepareCreatePreviewAsync(db,executor,draft);
  var customer=await db.CustomerAsync(executor.CompanyId,draft.CustomerId)??throw new RuleViolation("客户不存在或不可访问。");
  ResourceAuthorization.For("customer",customer.Access).RequireAll(audience);
  var payload=JsonSerializer.Serialize(draft);var previewJson=JsonSerializer.Serialize(preview);const string kind="loan";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,Operation="create",PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Payload=payload,Preview=previewJson})});
  return("已准备租借登记，台账尚未保存。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareLoanReturn(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["loanId","returnedOn","quantities"],"note");
  var loanId=ReadReference(args.GetProperty("loanId"),"$.loanId");
  var loan=await LoanService.Load(db,executor,loanId);ResourceAuthorization.For("loan",loan.Access).Require(executor,"loan.return");
  if(ObservedVersion(guard,"loan",loanId)!=loan.Version)throw new RuleViolation("租借记录已变化，请重新读取当前详情后再准备。","version_conflict");
  var quantitiesNode=args.GetProperty("quantities");if(quantitiesNode.ValueKind!=JsonValueKind.Array||quantitiesNode.GetArrayLength() is <1 or >100)throw ArgumentError("$.quantities","1～100 行的归还数量数组",quantitiesNode);
  var quantities=new Dictionary<Guid,decimal>();var quantityIndex=0;
  foreach(var item in quantitiesNode.EnumerateArray())
  {
   var path=$"$.quantities[{quantityIndex++}]";CheckObjectAt(item,path,"lineId","quantity");
   var lineId=ReadReference(item.GetProperty("lineId"),path+".lineId");
   if(!quantities.TryAdd(lineId,ReadNumber(item.GetProperty("quantity"),path+".quantity")))throw ArgumentError(path+".lineId","每行只能出现一次",item.GetProperty("lineId"));
  }
  var command=new LoanReturnCommand(loanId,loan.Version,Guid.NewGuid(),ReadDate(args.GetProperty("returnedOn"),"$.returnedOn"),args.TryGetProperty("note",out var note)?ReadText(note,"$.note"):"",quantities);
  ResourceAuthorization.For("loan",loan.Access).RequireAll(audience);
  var preview=await LoanService.PrepareReturnPreviewAsync(db,executor,command);
  var payload=JsonSerializer.Serialize(command);var previewJson=JsonSerializer.Serialize(preview);const string kind="loan";const string operation="return";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=previewJson})});
  return("已准备归还登记，台账尚未保存。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareLoanClose(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"loanId","date","reason");
  var loanId=ReadReference(args.GetProperty("loanId"),"$.loanId");
  var loan=await LoanService.Load(db,executor,loanId);ResourceAuthorization.For("loan",loan.Access).Require(executor,"loan.return");
  if(ObservedVersion(guard,"loan",loanId)!=loan.Version)throw new RuleViolation("租借记录已变化，请重新读取当前详情后再准备。","version_conflict");
  var command=new LoanCloseCommand(loanId,loan.Version,Guid.NewGuid(),ReadDate(args.GetProperty("date"),"$.date"),ReadText(args.GetProperty("reason"),"$.reason"));
  ResourceAuthorization.For("loan",loan.Access).RequireAll(audience);
  var preview=await LoanService.PrepareClosePreviewAsync(db,executor,command);
  var payload=JsonSerializer.Serialize(command);var previewJson=JsonSerializer.Serialize(preview);const string kind="loan";const string operation="close";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=previewJson})});
  return("已准备结束租借，台账尚未保存。",true);
 }
 static async Task CheckLoanProposal(IWorkspace db,Actor viewer,AgentProposal p)
 {
  if(p.Operation=="create")
  {
   var draft=JsonSerializer.Deserialize<LoanDraft>(p.PayloadJson)!;var customer=await db.CustomerAsync(viewer.CompanyId,draft.CustomerId)??throw new RuleViolation("客户来源已不存在。");
   ResourceAuthorization.For("customer",customer.Access).Require(viewer);viewer.Require("loan.view");if(draft.ContractId is Guid contractId)await ContractService.Load(db,viewer,contractId,includeAmounts:false);
  }
  else
  {
   var id=p.Operation=="close"?JsonSerializer.Deserialize<LoanCloseCommand>(p.PayloadJson)!.LoanId:JsonSerializer.Deserialize<LoanReturnCommand>(p.PayloadJson)!.LoanId;
   await LoanService.Load(db,viewer,id);
  }
  if(p.ResultId is Guid result)await LoanService.Load(db,viewer,result);
 }
 static async Task<Guid> ConfirmLoan(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var draft=JsonSerializer.Deserialize<LoanDraft>(p.PayloadJson)!;AgentLoanPreview preview;
  try{preview=await LoanService.PrepareCreatePreviewAsync(db,a,draft);}
  catch(RuleViolation ex)when(IsInvalidProposalPreview(ex)){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  if(Hash(new{p.Kind,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await LoanService.CreateWithinAsync(db,a,draft,p.Id);var loan=(await db.LoanAsync(a.CompanyId,id))!;
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,loan.Number);return id;
 }
 static async Task<Guid> ConfirmLoanReturn(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var command=JsonSerializer.Deserialize<LoanReturnCommand>(p.PayloadJson)!;AgentLoanPreview preview;
  try{preview=await LoanService.PrepareReturnPreviewAsync(db,a,command);}
  catch(RuleViolation ex)when(IsInvalidProposalPreview(ex)){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await BusinessAgentCommands.ReturnLoan.Execute(db,a,command);var loan=(await db.LoanAsync(a.CompanyId,id))!;
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,loan.Number);return id;
 }
 static async Task<Guid> ConfirmLoanClose(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var command=JsonSerializer.Deserialize<LoanCloseCommand>(p.PayloadJson)!;AgentLoanPreview preview;
  try{preview=await LoanService.PrepareClosePreviewAsync(db,a,command);}
  catch(RuleViolation ex)when(IsInvalidProposalPreview(ex)){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await BusinessAgentCommands.CloseLoan.Execute(db,a,command);var loan=(await db.LoanAsync(a.CompanyId,id))!;
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,loan.Number);return id;
 }
}
