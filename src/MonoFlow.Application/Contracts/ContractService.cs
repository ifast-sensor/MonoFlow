using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class ContractService(ICurrentUser current,IUnitOfWork database,IImageOptimizer? images=null)
{
 internal static async Task CheckLedgerAmounts(IWorkspace db,Guid company,Guid id,decimal? amount)
 {
  await ContractReceiptService.CheckAmount(db,company,id,amount);
  await ContractInvoiceService.CheckAmount(db,company,id,amount);
 }
 internal static ContractDraft Draft(Contract c)=>new(){OwnerId=c.OwnerId,IndependentRental=c.IndependentDraft,CustomerId=c.IndependentDraft?c.CustomerId:Guid.Empty,Lines=c.IndependentDraft?c.Lines.Select(QuoteLineInput.From).ToList():null,SigningPartyId=c.SigningPartyId,Amount=c.Amount,AmountReason=c.AmountReason,Billing=c.Billing,Contact=c.BusinessContact,CounterpartySigner=c.CounterpartySigner,CounterpartySignerTitle=c.CounterpartySignerTitle,Id=c.Id,OrderId=c.OrderId.GetValueOrDefault(),Version=c.Version,Date=c.Date,Title=c.Title,ExternalNumber=c.ExternalNumber,EffectiveFrom=c.EffectiveFrom,EffectiveTo=c.EffectiveTo,Terms=c.Terms??"",Payments=c.Payments.Select(p=>new PaymentMilestone{Position=p.Position,Label=p.Label,Trigger=p.Trigger,DueDate=p.DueDate,Amount=p.Amount,Percentage=p.Percentage}).ToList()};

 internal Task<ContractDraft> EditableDraftAsync(Guid id)=>run.Query(async(db,actor)=>
 {
  var record=await Load(db,actor,id);
  ResourceAuthorization.For(record).Require(actor,"contract.write","contract.amount.read");
  return Draft(record);
 });
 internal static Guid SourceOrder(Contract c)=>c.OrderId??throw new RuleViolation("历史合同保留原件，不办理订单合同的批准、签署或修订流程。");
 private readonly BusinessExecutor run=new(current,database);
 internal static async Task<Contract> Load(IWorkspace db,Actor a,Guid id,int? revision=null,bool includeAmounts=true)
 {
  var c=await db.ContractAsync(a.CompanyId,id,revision,false)??throw new RuleViolation("合同不存在或不可访问。");ResourceAuthorization.For("contract",c.Access).Require(a,"contract.view");if(includeAmounts&&ResourceAuthorization.For("contract",c.Access).Can(a,"contract.amount.read"))c=(await db.ContractAsync(a.CompanyId,id,revision))!;return c;
 }
 public Task<OrderContractLink?> MainContractLinkAsync(Guid order)=>run.Query((db,a)=>db.MainContractLinkAsync(a,order));
 public Task<SourceOrderLink?> SourceOrderLinkAsync(Guid order)=>run.Query((db,a)=>db.SourceOrderLinkAsync(a,order));
 public Task<Contract> GetAsync(Guid id,int? revision=null)=>run.Query(async(db,a)=>{
  var c=await Load(db,a,id,revision);
  if(!a.IsCustomer&&revision is null&&ResourceAuthorization.For(c).Can(a,"contract.amount.read")){
   c.Balance=await db.ContractBalanceAsync(a.CompanyId,id);
   c.Invoices=await db.InvoiceBalanceAsync(a.CompanyId,id);
  }
  return c;
 });
 public Task<PageResult<Contract>> PageAsync(BusinessListQuery q)=>run.Query((db,a)=>{a.Require("contract.view");q.Validate();return db.ContractPageAsync(a,q);});
 public Task<IReadOnlyList<ContractRevision>> RevisionsAsync(Guid id)=>run.Query(async(db,a)=>{await Load(db,a,id);return await db.ContractRevisionsAsync(a.CompanyId,id);});
 public Task<Guid> SaveAsync(ContractDraft input,Guid key)=>run.Write((db,a)=>SaveWithinAsync(db,a,input,key));
 internal static async Task<Guid> SaveWithinAsync(IWorkspace db,Actor a,ContractDraft input,Guid key)
 {
  var old=await db.ContractAsync(a.CompanyId,input.Id);
  if(old is null)
  {
   var requested=input.OwnerId;
   if(!input.IndependentRental&&requested is null)requested=(await db.OrderAsync(a.CompanyId,input.OrderId,false))?.OwnerId;
   input.OwnerId=(await DocumentOwners.ResolveAsync(db,a,requested)).Id;
  }
  else{DocumentOwners.EnsureUnchanged(input.OwnerId,old.OwnerId);input.OwnerId??=old.OwnerId;}
  if((input.IndependentRental||old?.IndependentDraft==true)&&!(old is not null&&(old.Status=="approved"||IsMetadataChange(input,old))))return await SaveRentalWithinAsync(db,a,input,key,old);
  if(input.OrderId!=Guid.Empty)await db.LockOrderAsync(a.CompanyId,input.OrderId);
  if(old is not null&&(old.OrderId.GetValueOrDefault()!=input.OrderId||old.IndependentDraft!=input.IndependentRental))throw new RuleViolation("已有合同不能更换来源。");var access=old?.Access??DocumentOwners.Access(a,input.OwnerId);ResourceAuthorization.For("contract",access).Require(a,"contract.view","contract.write","contract.amount.read");
  return await BusinessExecutor.Once(db,a,"contract.save",key,input,async()=>
  {
   if(old is not null&&(old.Status=="approved"||old.Status=="draft"&&IsMetadataChange(input,old)))
   {
    var corrected=await ValidateMetadataChange(db,a,input,old);
    if(input.Title!=old.Title||corrected!=old.BusinessContact)await db.CorrectContractMetadataAsync(a,old,input.Title,corrected);
    return old.Id;
   }
   if(old is not null)await DocumentFlowService.EnsureEditableWithinAsync(db,a,new("contract",old.Id,old.VersionId));
   var o=await ValidateDraftAsync(db,a,input,old);
   var contact=await ContactAsync(db,a,input,o,old);
   var party=await SigningPartyService.ResolveAsync(db,a,input,old);
   await db.SaveContractAsync(a,input,o,old);await DocumentFlowService.InitializeWithinAsync(db,a,new("contract",input.Id));await db.SaveContractPartyAsync(a.CompanyId,old?.VersionId??(await db.ContractAsync(a.CompanyId,input.Id))!.VersionId,party.Id,party.Profile);await db.SaveBusinessContactAsync("contract_versions",a.CompanyId,old?.VersionId??(await db.ContractAsync(a.CompanyId,input.Id))!.VersionId,contact);return input.Id;
  });
 }
 // Title corrections preserve approval and immutable files. Restore only permitted metadata before
 // comparing the complete draft, so newly added commercial fields remain locked by default.
 internal static bool IsMetadataChange(ContractDraft input,Contract old)
 {
  var expected=Draft(old);expected.Title=input.Title;
  if(old.Status=="approved"||input.Contact is null)expected.Contact=input.Contact;
  if(input.Amount is null)expected.Amount=null;
  if(input.Billing is null)expected.Billing=null;
  if(input.SigningPartyId is null)expected.SigningPartyId=null;
  return System.Text.Json.JsonSerializer.Serialize(input)==System.Text.Json.JsonSerializer.Serialize(expected);
 }
 internal static async Task<ContactSnapshot> ValidateMetadataChange(IWorkspace db,Actor a,ContractDraft input,Contract old)
 {
  BusinessExecutor.Version(old.Version,input.Version);BusinessExecutor.State(old.Status,"draft","approved");
  if(!IsMetadataChange(input,old))throw new RuleViolation("签署前可微调业务标题；已批准合同另可更正商务联系人、电话和邮箱。其他内容请先办理退回或修订。");
  Rules.Required(input.Title,"合同标题",160);if(input.Title.Any(char.IsControl))throw new RuleViolation("标题不能包含换行或控制字符。");
  return await DocumentContactService.Resolve(db,a,old.CustomerId,input.Contact,old.BusinessContact);
 }
 private static async Task<SalesDocument> ValidateDraftAsync(IWorkspace db,Actor a,ContractDraft input,Contract? old)
 {
   if(input.IndependentRental)throw new RuleViolation("独立租赁拟稿请使用租赁物件与合同总额。");
   var o=await db.OrderAsync(a.CompanyId,input.OrderId,old is null||input.ReviewedOrderVersion.HasValue)??throw new RuleViolation("订单不存在。");
   if(old is null){var owner=await DocumentOwners.ResolveAsync(db,a,input.OwnerId??o.OwnerId);input.OwnerId=owner.Id;}
   else DocumentOwners.EnsureUnchanged(input.OwnerId,old.OwnerId);
   try{BusinessExecutor.State(o.Status,"draft","confirmed");}catch(RuleViolation ex)when(ex.Code=="state_conflict"){ResourceAuthorization.For("order",o.Access).Require(a,"order.view","order.amount.read");var state=await DocumentFlowService.BusinessStateWithinAsync(db,a,await DocumentFlowService.SubjectAsync(db,a,new("order",o.Id)));ex.Data["businessContext"]=new{kind="order",id=o.Id,requiredStatuses=new[]{"draft","confirmed"},current=state.State};throw;}
   if(old is null){if(await db.HasContractAsync(a.CompanyId,input.OrderId))throw new RuleViolation("该订单已有主合同，请通过合同列表查看或联系合同负责人。");ResourceAuthorization.For("order",o.Access).Require(a,"order.view","order.amount.read");if(input.Id==Guid.Empty||input.Version!=0)throw new RuleViolation("合同标识或版本无效。");BusinessExecutor.NumberingDate(input.Date);}else{BusinessExecutor.Version(old.Version,input.Version);BusinessExecutor.State(old.Status,"draft");if(input.Date!=old.Date)throw new RuleViolation("该修订版日期不能直接修改。");}
   if(input.ReviewedOrderVersion is long reviewed)
   {
    ResourceAuthorization.For("order",o.Access).Require(a,"order.view","order.amount.read");
    BusinessExecutor.Version(o.Version,reviewed);
    if(old is not null && !old.DraftOrderSource)throw new RuleViolation("此合同不能更新来源订单快照。");
   }
   var problems=new List<string>();
   await ContactAsync(db,a,input,o,old);Rules.Length(input.CounterpartySigner,80,problems,"对方签署人");Rules.Length(input.CounterpartySignerTitle,100,problems,"签署人职务");
   input.Billing?.Validate(problems);Rules.Required(input.Title,"合同标题",160,problems);Rules.Length(input.ExternalNumber,100,problems,"对方合同号");ContractRules.Terms(input.Terms,problems);if(input.EffectiveFrom is not null&&input.EffectiveTo<input.EffectiveFrom)Rules.Fail(problems,"合同结束日期不能早于开始日期。");var baseAmount=old is null||input.ReviewedOrderVersion.HasValue?o.Gross!.Value:old.Lines.Sum(l=>l.Gross??0);var amount=input.Amount??old?.Amount??baseAmount;if(amount<=0||amount!=PricingCalculator.Round(amount))Rules.Fail(problems,"合同约定总额须为正数且保留两位小数。");if(amount!=baseAmount){if(old is null||amount!=old.Amount||input.ReviewedOrderVersion.HasValue)a.Require("contract.amount.override",old?.Access??DocumentOwners.Access(a,input.OwnerId));Rules.Required(input.AmountReason,"合同金额差异原因",1000,problems);}Rules.Length(input.AmountReason,1000,problems,"合同金额差异原因");if(input.Payments.Count>0 || !(old?.DraftOrderSource??(o.Status=="draft")))ContractRules.Payments(input.Payments,amount,problems);
   if(old is not null)await ContractService.CheckLedgerAmounts(db,a.CompanyId,old.Id,amount);
   // Contract drafting carries the most fields of any document and both prepare tools land here, so one
   // attempt now names every defect instead of spending a model round per field.
   if(Rules.Violation(problems) is {} invalid)throw invalid;
   return o;
 }
 internal static Task<ContactSnapshot> ContactAsync(IWorkspace db,Actor a,ContractDraft input,SalesDocument order,Contract? old)=>DocumentContactService.Resolve(db,a,order.CustomerId,input.Contact,old?.BusinessContact??order.BusinessContact);
 internal static string? SourceOrderActionIssue(Contract contract,string action,bool enteringReview)
 {
  if(!contract.OrderId.HasValue)return null;
  var status=contract.OrderStatus;
  if(action=="approve" || enteringReview && contract.Status=="draft"){
   if(status is not ("draft" or "confirmed"))return "来源订单须为草稿或已确认才能送审或批准合同。";
   if(contract.OrderLinesChanged)return "来源订单明细已变化，请在合同中核对并更新明细、付款约定和正文后再送审。";
   if(contract.DraftOrderSource){
    if(contract.Payments.Count==0)return "请补齐付款约定后送审。";
    var problems=new List<string>();
    ContractRules.Payments(contract.Payments,contract.Amount!.Value,problems);
    return problems.FirstOrDefault();
   }
  }
  if(action=="sign" && status!="confirmed")return "请先确认来源订单，再登记合同签署。";
  if(action=="revise" && !(status=="confirmed" || status=="draft" && contract.Status=="approved"))return "当前来源订单状态不支持合同修订。";
  if(action=="archive" && status is not ("confirmed" or "closed"))return "当前来源订单状态不支持合同归档。";
  return null;
 }
 public Task<Guid> ActAsync(ContractAction cmd,string action)=>run.Write((db,a)=>ActWithinAsync(db,a,cmd,action));
 internal static async Task<Guid> ActWithinAsync(IWorkspace db,Actor a,ContractAction cmd,string action)
 {
  var c=await Load(db,a,cmd.Id);await LockContractSourceAsync(db,a,c);var permission=action switch{"approve"=>"contract.approve","sign"=>"contract.sign","archive"=>"contract.archive","revise"=>"contract.write",_=>throw new RuleViolation("未知合同操作。")};ResourceAuthorization.For(c).Require(a,permission);ResourceAuthorization.For("contract",c.Access).Require(a,"contract.amount.read");if(action=="sign")ResourceAuthorization.For("contract",c.Access).Require(a,"contract.attachment.read");
  return await BusinessExecutor.Once(db,a,"contract."+action,cmd.Key,cmd,async()=>
  {
   BusinessExecutor.Version(c.Version,cmd.Version);var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("contract",c.Id,c.VersionId),action,cmd.FlowTransition);
   switch(action)
   {
    case "approve":BusinessExecutor.State(c.Status,"draft");if(!c.IndependentDraft||c.Payments.Count>0)ContractRules.Payments(c.Payments,c.Amount??throw new RuleViolation("付款节点缺少合同总额。"));var body=await ApprovalBodyAsync(db,a,c,cmd.FileId);cmd=cmd with{FileId=body.FileId,BodyPdfFileId=body.PdfFileId};break;
    case "sign":BusinessExecutor.State(c.Status,"approved");await ContractService.CheckLedgerAmounts(db,a.CompanyId,c.Id,c.Amount);if(c.BodyTitleNeedsReview)throw new RuleViolation(ContractRules.BodyTitleReviewMessage);if(cmd.SignedDate is null||cmd.SignedDate>BusinessDate.Today)throw new RuleViolation("请选择不晚于今天的签署日期。");var file=cmd.FileId is Guid fileId?await db.ContractFileAsync(a.CompanyId,fileId,false):null;if(file is null||file.ContractId!=c.Id||file.VersionId!=c.VersionId||(await db.AttachmentAsync(a.CompanyId,file.Id))?.Category!="签署件")throw new RuleViolation("请选择当前合同版本的签署文件。");break;
    case "archive":BusinessExecutor.State(c.Status,"signed");await ContractReceiptService.CheckArchive(db,c,cmd.SettlementChecked);break;
    case "revise":BusinessExecutor.State(c.Status,"approved","signed","archived");break;
   }
   if(action=="sign"&&c.OrderId is Guid order&&await db.OrderSettlementAsync(a.CompanyId,order) is {ContractId:null} prior){
    prior.RequireCoverage(c.Amount);
    await db.TransferOrderSettlementAsync(a,c,order);
   }
   await db.ContractActionAsync(a,c,action,cmd);if(action=="revise")await DocumentFlowService.InitializeWithinAsync(db,a,new("contract",c.Id));else await DocumentFlowService.CompleteActionWithinAsync(db,a,flow);return c.Id;
  });
 }
 public Task<Guid> CancelAsync(SalesAction cmd)=>run.Write((db,a)=>CancelWithinAsync(db,a,cmd));
 internal static async Task<Guid> CancelWithinAsync(IWorkspace db,Actor a,SalesAction cmd)
 {
  var c=await Load(db,a,cmd.Id);await LockContractSourceAsync(db,a,c);ResourceAuthorization.For("contract",c.Access).Require(a,"contract.cancel","contract.amount.read");
  return await BusinessExecutor.Once(db,a,"contract.cancel",cmd.Key,cmd,async()=>
  {
   BusinessExecutor.Version(c.Version,cmd.Version);BusinessExecutor.State(c.Status,"draft","approved");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("contract",c.Id,c.VersionId),"cancel",cmd.FlowTransition);
   if(c.OrderId is Guid source){var o=await db.OrderAsync(a.CompanyId,source,false)??throw new RuleViolation("订单不存在。");BusinessExecutor.State(o.Status,c.DraftOrderSource?["draft","confirmed","cancelled"]:["confirmed"]);}
   if(c.OrderId is Guid sourceOrder?(await db.OrderEndChecksAsync(a.CompanyId,sourceOrder)).HasSignedContract:(await db.ContractRevisionsAsync(a.CompanyId,c.Id)).Any(r=>r.SignedDate.HasValue))throw new RuleViolation("该合同存在已签署历史，不能直接取消；请办理合同变更。");
   var reason=Rules.Required(cmd.Note,"取消原因",1000);await db.CancelContractAsync(a,c,reason);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,reason);return c.Id;
  });
 }
 public Task<IReadOnlyList<ContractFile>> FilesAsync(Guid id,int? revision=null)=>run.Query(async(db,a)=>{var c=await Load(db,a,id,revision);ResourceAuthorization.For("contract",c.Access).Require(a,"contract.amount.read","contract.attachment.read");return await db.ContractFilesAsync(a.CompanyId,c.Id,c.VersionId);});
 public Task<ContractFile> DownloadAsync(Guid id,bool contents=true)=>run.Read(async(db,a)=>
 {
  var file=await db.ContractFileAsync(a.CompanyId,id,false)??throw new RuleViolation("文件不存在或不可访问。");var c=await Load(db,a,file.ContractId);ResourceAuthorization.For("contract",c.Access).Require(a,"contract.amount.read","contract.attachment.read");return contents?(await db.ContractFileAsync(a.CompanyId,id,true))!:file;
 });
 public async Task<Guid> UploadAsync(Guid id,long version,Guid key,string name,Stream input)
 {
  var c=await GetAsync(id);return await new AttachmentService(current,database,images).UploadAsync(new(new("contract",id,c.VersionId),version,key,"签署件","",true,true),name,input);
 }
}
