using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed class DocumentCorrectionInput
{
 public bool RecordingCorrection {get;set;}=true;
 [Description("单据类型：order、contract、shipment 或 loan。")]
 public string Kind {get;set;}="";
 [Description("目标单据 ID。")]
 public Guid Id {get;set;}
 [Description("读取到的单据当前版本。")]
 public long Version {get;set;}
 [Description("本次纠正原因，必填。")]
 public string Reason {get;set;}="";
 [Description("支持纠正的原件或事实依据，可选。")]
 public string Basis {get;set;}="";
 [Description("当前单据的业务日期。")]
 public DateOnly? Date {get;set;}
 [Description("合同的我方负责人账号 ID。")]
 public Guid? OwnerId {get;set;}
 [Description("合同的我方签约主体 ID。")]
 public Guid? SigningPartyId {get;set;}
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
 [Description("对方合同号，最多 100 字，空字符串清空。")]
 public string? ExternalNumber {get;set;}
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
 [Description("合同的对方商务联系人。仅提交要改的字段，省略保留，空字符串清空该字段。")]
 public ContractContactEdit? Contact {get;set;}
 public List<PaymentMilestone>? Payments {get;set;}
 [Description("待纠正的明细行。普通商业新增行须提供价格、税率和减免；历史归档合同新增标的必填数量，未知价格可省略，归档总额及付款计划独立保存。")]
 public List<DocumentCorrectionEdit> Lines {get;set;}=[];
}
public sealed class DocumentCorrectionEdit
{
 [Description("已有行的标识；新增行使用新的 UUID，并提供产品、SKU 和规格版本。")]
 public Guid LineId {get;set;}
 public bool Add {get;set;}
 public bool Remove {get;set;}
 public decimal? Quantity {get;set;}
 public string? Description {get;set;}
 public string? GroupName {get;set;}
 public decimal? UnitPrice {get;set;}
 public decimal? GrossUnitPrice {get;set;}
 public decimal? DiscountPercent {get;set;}
 public decimal? TaxRate {get;set;}
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
 [Description("历史归档合同明细中需恢复为未记录的字段：price、taxRate 或 discountPercent。")]
 public string[]? ClearFields {get;set;}
 public bool HasCommercialChanges=>ClearFields is {Length:>0}||Add||Remove||Quantity.HasValue||UnitPrice.HasValue||GrossUnitPrice.HasValue||DiscountPercent.HasValue||TaxRate.HasValue;
 public Guid ProductId {get;set;}
 public Guid SpecificationId {get;set;}
 public long SpecificationVersion {get;set;}
 [Description("替换定制属性时设为 true，并提供完整的 customSpecifications。")]
 public bool ReplaceCustomization {get;set;}
 public List<SpecificationValue>? CustomSpecifications {get;set;}
}
public sealed record DocumentLineIdentity(Guid ProductId,string ProductCode,string ProductName,string Brand,string Manufacturer,string Kind,string Unit,string ParameterSnapshot,string SpecificationJson);
public sealed record DocumentCorrectionRow(Guid Id,int Position,decimal Quantity,DocumentLineIdentity Before,DocumentLineIdentity After)
{
 public bool Added {get;init;} public bool Removed {get;init;}
 public decimal? CorrectedQuantity {get;init;}
 public string? BeforeDescription {get;init;} public string? Description {get;init;}
 public string? BeforeGroupName {get;init;} public string? GroupName {get;init;}
 public SalesLine? BeforeCommercial {get;init;} public SalesLine? Commercial {get;init;}
}
public sealed record DocumentCorrectionDocument(string Kind,Guid Id,string Number,long Version,Guid? VersionId,string Status,IReadOnlyList<DocumentCorrectionRow> Lines)
{
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
 public ContractCorrectionChange? Owner {get;init;}
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
 public ContractCorrectionChange? SigningParty {get;init;}
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
 public ContractNumberChange? ExternalNumber {get;init;}
 [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
 public ContractContactChange? Contact {get;init;}
 [JsonIgnore]
 public ContractCorrectionOptions? ContractOptions {get;init;}
 public string? CorrectedStatus {get;init;}
 public bool InventoryOnly {get;init;}
 public bool HistoricalArchive {get;init;}
 public DateOnly Date {get;init;} public DateOnly? CorrectedDate {get;init;}
 public PricingTotals? BeforeTotals {get;init;} public PricingTotals? Totals {get;init;}
 public decimal? BeforeAmount {get;init;} public decimal? Amount {get;init;}
 [JsonIgnore] public bool InvalidatesSettlement=>Kind=="contract"&&Status=="archived"&&Amount.HasValue&&Amount!=BeforeAmount;
 public IReadOnlyList<PaymentMilestone>? BeforePayments {get;init;} public IReadOnlyList<PaymentMilestone>? Payments {get;init;}
}
public sealed record DocumentCorrectionPreview(string Kind,Guid Id,string Number,string Reason,string Basis,IReadOnlyList<DocumentCorrectionDocument> Documents);
public sealed record DocumentCorrectionReference(
 [property: Description("单据类型：order、contract、shipment 或 loan。")] string Kind,
 [property: Description("目标单据 ID。")] Guid Id);
public partial interface IWorkspace
{
 Task<IReadOnlyList<DocumentCorrectionReference>> DocumentCorrectionRelatedAsync(Guid company,string kind,Guid id,Guid[] lines);
 Task<bool> CanRemoveCorrectionLineAsync(Guid company,string kind,Guid document,Guid line);
 Task LockDocumentCorrectionAsync(Guid company,string kind,Guid id);
 Task SaveDocumentCorrectionAsync(Actor actor,DocumentCorrectionInput input,DocumentCorrectionPreview preview);
}

// Recording corrections share the same authorization, dependency preview and atomic commit for UI and Agent.
public sealed partial class DocumentCorrectionService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public static string Permission(string kind)=>kind+".recording.correct";
 public static bool Supports(string kind,string status)=>kind switch{"order"=>status is "draft" or "confirmed" or "closed","contract"=>status is "draft" or "approved" or "signed" or "archived","shipment"=>status is "draft" or "posted" or "received","loan"=>LoanStatuses.Contains(status),_=>false};
 public Task<DocumentCorrectionDocument> GetAsync(string kind,Guid id)=>run.Query(async(db,a)=>{
  var d=await LoadAsync(db,a,kind,id,true);
  var commercial=await ReadCommercialAsync(db,a,d,false);
  var contract=kind=="contract"?await ContractService.Load(db,a,id,includeAmounts:commercial is not null):null;
  var inventory=kind=="loan"||contract?.IndependentDraft==true;
  return new DocumentCorrectionDocument(d.Kind,d.Id,d.Number,d.Version,d.VersionId,d.Status,d.Lines.Select(l=>new DocumentCorrectionRow(l.Id,l.Position,l.Quantity,l.Identity,l.Identity){BeforeDescription=l.Description,BeforeGroupName=l.GroupName,BeforeCommercial=inventory?null:commercial?.SingleOrDefault(c=>c.Id==l.Id&&(c.PriceSource==PricingCalculator.UnrecordedPriceSource||c.UnitPrice.HasValue||c.GrossUnitPrice.HasValue))}).ToArray()){Date=d.Date,InventoryOnly=inventory,HistoricalArchive=contract?.DirectArchive==true,BeforePayments=commercial is null?null:contract?.Payments,ContractOptions=contract is null?null:await ContractOptionsAsync(db,a,contract)};
 });
 public Task<DocumentCorrectionPreview> PreviewAsync(DocumentCorrectionInput input)=>run.Query((db,a)=>PrepareAsync(db,a,input));
 public Task<Guid> SaveAsync(DocumentCorrectionInput input,DocumentCorrectionPreview reviewed,Guid key)=>run.Write((db,a)=>BusinessExecutor.Once(db,a,"document.correction",key,new{input,reviewed},()=>SaveReviewedAsync(db,a,input,PreviewHash(input,reviewed))));
 internal static string PreviewHash(DocumentCorrectionInput input,DocumentCorrectionPreview preview)=>BusinessExecutor.Fingerprint(new{input,preview});
 internal static async Task<Guid> SaveReviewedAsync(IWorkspace db,Actor a,DocumentCorrectionInput input,string previewHash)
 {
  var preview=await PrepareAsync(db,a,input,saving:true);
  if(PreviewHash(input,preview)!=previewHash)throw new RuleViolation("关联单据已变化，请重新核对全部纠正内容。","version_conflict");
  await db.SaveDocumentCorrectionAsync(a,input,preview);return input.Id;
 }
 internal sealed record Row(Guid Id,int Position,decimal Quantity,DocumentLineIdentity Identity,DocumentCorrectionReference Root,Guid RootLine,string Description="",string GroupName="");
 internal sealed record Document(string Kind,Guid Id,string Number,long Version,Guid? VersionId,string Status,IReadOnlyList<Row> Lines,DateOnly Date);
 internal static async Task<Document> LoadAsync(IWorkspace db,Actor a,string kind,Guid id,bool write)
 {

  if(kind=="order"){
   var d=await SalesService.Load(db,a,id,true,includeAmounts:false);if(write)ResourceAuthorization.For("order",d.Access).Require(a,Permission("order"));
   return new(kind,id,d.Number,d.Version,null,d.Status,d.Lines.Select(l=>new Row(l.Id,l.Position,l.Quantity,Identity(l),new(kind,id),l.Id,l.Description,l.GroupName)).ToArray(),d.Date);
  }
  if(kind=="contract"){
   var d=await ContractService.Load(db,a,id,includeAmounts:false);if(write)ResourceAuthorization.For(d).Require(a,Permission("contract"));
   return new(kind,id,d.Number,d.Version,d.VersionId,d.Status,d.Lines.Select(l=>new Row(l.Id,l.Position,l.Quantity,Identity(l),d.OrderId is {} order?new("order",order):new(kind,id),d.OrderId.HasValue?l.SourceLineId??Guid.Empty:l.Id,l.Description,l.GroupName)).ToArray(),d.Date);
  }
  if(kind=="shipment"){
   var d=await ShipmentService.Load(db,a,id);if(write)ShipmentService.RequireAccess(a,d,Permission("shipment"));
   return new(kind,id,d.Number,d.Version,null,d.Status,d.Lines.Select(l=>new Row(l.Id,l.Position,l.Quantity,new(l.ProductId,l.ProductCode,l.ProductName,l.Brand,l.Manufacturer,ProductKinds.Goods,l.Unit,l.ParameterSnapshot,l.SpecificationJson),l.OrderItemId.HasValue&&l.OrderId is {} order?new("order",order):d.LoanId is {} loan?new("loan",loan):new(kind,id),l.OrderItemId??l.LoanItemId??l.Id,"",l.GroupName)).ToArray(),d.Date);
  }
  if(kind=="loan"){
   var d=await LoanService.Load(db,a,id);if(write)ResourceAuthorization.For("loan",d.Access).Require(a,Permission("loan"));
   return new(kind,id,d.Number,d.Version,null,d.Status,d.Lines.Select(l=>new Row(l.Id,l.Position,l.Quantity,new(l.ProductId,l.ProductCode,l.ProductName,"","",ProductKinds.Goods,l.Unit,"[]","{}"),new(kind,id),l.Id)).ToArray(),d.LoanDate);
  }
  throw new RuleViolation("不支持此单据的录入纠正。");
 }
 static DocumentLineIdentity Identity(SalesLine l)=>new(l.ProductId,l.ProductCode,l.ProductName,l.Brand,l.Manufacturer,l.Kind,l.Unit,l.ParameterSnapshot,l.SpecificationJson);
 internal static async Task<DocumentCorrectionPreview> PrepareAsync(IWorkspace db,Actor a,DocumentCorrectionInput input,bool saving=false)
 {
  if(!input.RecordingCorrection||input.Kind is not("order" or "contract" or "shipment" or "loan"))throw new RuleViolation("录入纠正类型无效。");
  Rules.Required(input.Reason,"纠正原因",1000);if(input.Basis.Length>2000)throw new RuleViolation("纠正依据最多 2000 字。");
  if(input.Lines.Any(l=>l is null||l.CustomSpecifications?.Any(v=>v is null)==true)||input.Payments?.Any(p=>p is null)==true)throw new RuleViolation("明细、定制属性和付款节点须为有效记录。");
  if(input.Lines.Any(l=>l.CustomSpecifications is not null&&!l.ReplaceCustomization))throw new RuleViolation("提供定制属性列表时须明确替换定制属性。");
  if(input.Payments is not null&&(input.Kind!="contract"||!input.Lines.Any(l=>l.HasCommercialChanges)))throw new RuleViolation("付款节点仅用于随合同明细金额一起纠正，请从合同入口核对。");
  if(input.Date is {} date)BusinessExecutor.DocumentDate(date);
  var contractFields=input.OwnerId.HasValue||input.SigningPartyId.HasValue||input.ExternalNumber is not null||input.Contact is not null;
  if(contractFields&&input.Kind!="contract")throw new RuleViolation("合同负责人、我方签约主体、对方合同号和联系人仅可从合同入口纠正。");
  Rules.Length(input.ExternalNumber,100,label:"对方合同号");
  if((input.Lines.Count==0&&!input.Date.HasValue&&!contractFields)||input.Lines.Select(l=>l.LineId).Distinct().Count()!=input.Lines.Count)throw new RuleViolation("请选择需要纠正的明细，且不能重复。");
  var initial=await LoadAsync(db,a,input.Kind,input.Id,true);BusinessExecutor.Version(initial.Version,input.Version);
  if(!Supports(input.Kind,initial.Status))throw new RuleViolation("当前状态不支持录入纠正。","state_conflict");
  if(input.Lines.Any(e=>e.Add||e.Remove)&&input.Kind=="shipment")throw new RuleViolation("发货录入纠正保留原行；新增待发批次或取消实际发货请使用发货/冲正流程。");
  var addRoot=new DocumentCorrectionReference(input.Kind,input.Id);
  if(input.Kind=="contract"){
   var contract=await ContractService.Load(db,a,input.Id,includeAmounts:false);
   if(contract.DirectArchive&&input.Payments is not null)throw new RuleViolation("历史合同的总金额和付款计划独立保存，不随明细补录修改。");
   if(contract.OrderId is {} sourceOrder)addRoot=new("order",sourceOrder);
  }
  var edits=input.Lines.Select(e=>{
   if(e.LineId==Guid.Empty||e.Add&&e.Remove)throw new RuleViolation("明细行标识或增删操作无效。");
   var row=initial.Lines.SingleOrDefault(l=>l.Id==e.LineId);
   if(e.Add){if(row is not null||e.ProductId==Guid.Empty||e.SpecificationId==Guid.Empty)throw new RuleViolation("新增行须使用新的行标识并选择产品和 SKU。");row=new(e.LineId,0,0,new(Guid.Empty,"","","","","","","[]","{}"),addRoot,e.LineId);}
   return (Edit:e,Row:row??throw new RuleViolation("明细不属于当前单据。"));
  }).ToArray();
  if(edits.Any(e=>e.Row.RootLine==Guid.Empty))throw new RuleViolation("来源明细尚未对应，请先核对来源关系，不能单独覆盖产品。");
  if(edits.Select(e=>(e.Row.Root,e.Row.RootLine)).Distinct().Count()!=edits.Length)throw new RuleViolation("同一来源明细只能纠正一次。");
  var commercialOrigin=input.Kind is "order" or "contract";
  var sharedEdits=edits.Where(e=>commercialOrigin||ChangesLinkedIdentity(e.Edit)).ToArray();
  // Quantity checks share the source balance even when only one shipment will be written.
  var roots=edits.Select(e=>e.Row.Root).Distinct().OrderBy(r=>r.Kind=="order"?0:r.Kind=="loan"?1:2).ThenBy(r=>r.Id).ToArray();
  if(saving)foreach(var root in roots)await db.LockDocumentCorrectionAsync(a.CompanyId,root.Kind,root.Id);
  var references=new HashSet<DocumentCorrectionReference>{new(input.Kind,input.Id)};
  foreach(var root in roots){
   var shared=sharedEdits.Where(e=>e.Row.Root==root).ToArray();
   if(shared.Length==0)continue;
   references.Add(root);
   if(commercialOrigin&&root.Kind=="order"){
    var lines=shared.Any(e=>e.Edit.Add)?[]:shared.Select(e=>e.Row.RootLine).ToArray();
    var related=await db.DocumentCorrectionRelatedAsync(a.CompanyId,root.Kind,root.Id,lines);
    references.UnionWith(related.Where(r=>r.Kind=="contract"));
   }
   var identityLines=shared.Where(e=>ChangesLinkedIdentity(e.Edit)).Select(e=>e.Row.RootLine).ToArray();
   if(identityLines.Length>0)references.UnionWith(await db.DocumentCorrectionRelatedAsync(a.CompanyId,root.Kind,root.Id,identityLines));
  }
  if(saving)foreach(var reference in references.Where(r=>!roots.Contains(r)).OrderBy(r=>r.Kind).ThenBy(r=>r.Id))await db.LockDocumentCorrectionAsync(a.CompanyId,reference.Kind,reference.Id);
  var documents=new List<DocumentCorrectionDocument>();
  var targets=new Dictionary<Guid,(Product Product,ProductSpecification Sku,string Parameters)>();
  foreach(var edit in input.Lines.Where(e=>e.ProductId!=Guid.Empty||e.SpecificationId!=Guid.Empty||e.ReplaceCustomization)){
   a.Require("product.view");
   var product=await db.ProductAsync(a.CompanyId,edit.ProductId,false)??throw new RuleViolation("目标产品不存在。");
   if(input.Kind=="loan"&&product.Kind!=ProductKinds.Goods)throw new RuleViolation("租借台账只支持实物产品。");
   if(!product.Active||product.FulfillmentBlocked)throw new RuleViolation("目标产品已停用或暂停履约。");
   var sku=(await db.ProductSpecificationsAsync(a.CompanyId,product.Id,false)).SingleOrDefault(s=>s.Id==edit.SpecificationId&&s.Active)??throw new RuleViolation("请选择目标产品下的启用 SKU。");BusinessExecutor.Version(sku.Version,edit.SpecificationVersion);
   var definitions=await db.ParameterDefinitionsAsync(a.CompanyId,product.CategoryId);var values=await db.ParameterValuesAsync(a.CompanyId,product.Id);ProductParameters.Validate(definitions.Where(d=>d.Active).ToArray(),values);
   targets.Add(edit.LineId,(product,sku,SalesService.SerializeParameterSnapshot(definitions,values)));
  }
  foreach(var reference in references.OrderBy(r=>r.Kind=="order"?0:r.Kind=="loan"?1:2).ThenBy(r=>r.Kind).ThenBy(r=>r.Id)){
   var doc=await LoadAsync(db,a,reference.Kind,reference.Id,true);if(doc.Kind==input.Kind&&doc.Id==input.Id)BusinessExecutor.Version(doc.Version,input.Version);
   foreach(var edit in edits.Where(e=>e.Row.Root==reference&&!e.Edit.Add))if(!doc.Lines.Any(l=>l.Id==edit.Row.RootLine))throw new RuleViolation("来源明细已变化，请重新读取单据。","version_conflict");
   var appended=new List<Row>();
   if(doc.Kind is "order" or "contract" or "loan")foreach(var entry in edits.Where(e=>e.Edit.Add)){
    var root=doc.Kind=="contract"&&(await ContractService.Load(db,a,doc.Id,includeAmounts:false)).OrderId is {} source?new DocumentCorrectionReference("order",source):reference;
    if(entry.Row.Root!=root)continue;
    var target=targets[entry.Edit.LineId];var identity=new DocumentLineIdentity(target.Product.Id,target.Product.Code,target.Product.Name,target.Product.Brand,"",target.Product.Kind,target.Product.Unit,target.Parameters,JsonSerializer.Serialize(LineSpecification.FromSku(target.Sku)));
    appended.Add(new(entry.Edit.LineId,doc.Lines.Select(l=>l.Position).DefaultIfEmpty().Max()+appended.Count+1,0,identity,root,entry.Edit.LineId));
   }
   if(appended.Count>0)doc=doc with{Lines=doc.Lines.Concat(appended).ToArray()};
   var rows=new List<DocumentCorrectionRow>();
   foreach(var row in doc.Lines){
    var match=edits.SingleOrDefault(e=>e.Row.Root==row.Root&&e.Row.RootLine==row.RootLine);if(match.Edit is null)continue;
    var after=row.Identity;
    if(targets.TryGetValue(match.Edit.LineId,out var target)){
    var (product,sku,parameters)=target;
    if(product.Kind!=row.Identity.Kind||product.Unit!=row.Identity.Unit)throw new RuleViolation("录入纠正须保持每张关联单据的产品类型与计量单位；实际换货请按业务变更办理。");
    var custom=match.Edit.ReplaceCustomization?match.Edit.CustomSpecifications:LineSpecification.Read(row.Identity.SpecificationJson).CustomSpecifications;
    after=new DocumentLineIdentity(product.Id,product.Code,product.Name,sku.Brand is {Length:>0}?sku.Brand:product.Brand,"",product.Kind,product.Unit,parameters,JsonSerializer.Serialize(LineSpecification.FromSku(sku).WithCustomization(custom)));
    if(product.Id==row.Identity.ProductId)after=after with{Manufacturer=row.Identity.Manufacturer,ParameterSnapshot=row.Identity.ParameterSnapshot};
    // Loan lines carry product identity only; SKU snapshots belong to their shipment lines.
    if(doc.Kind=="loan")after=row.Identity with{ProductId=product.Id,ProductCode=product.Code,ProductName=product.Name,Brand="",Manufacturer="",ParameterSnapshot="[]",SpecificationJson="{}"};
    }
    rows.Add(new(row.Id,row.Position,row.Quantity,row.Identity,after));
   }
   var corrected=await CorrectValuesAsync(db,a,input,initial,doc,rows,edits.Select(e=>(e.Edit,e.Row.Root,e.Row.RootLine)).ToArray());
   if(contractFields&&reference==new DocumentCorrectionReference(input.Kind,input.Id))
    corrected=await CorrectContractFieldsAsync(db,a,input,corrected);
   corrected=corrected with{Lines=corrected.Lines.Where(HasLineChange).ToArray()};
   if(corrected.Lines.Count==0&&!corrected.CorrectedDate.HasValue&&corrected.Owner is null&&corrected.SigningParty is null&&corrected.ExternalNumber is null&&corrected.Contact is null)continue;
   if(!Supports(doc.Kind,doc.Status))throw new RuleViolation($"关联单据 {doc.Number} 的当前状态不支持录入纠正，本次修改需要同步该单据。","state_conflict");
   if(corrected.Kind=="contract"&&corrected.Amount.HasValue)await ContractService.CheckLedgerAmounts(db,a.CompanyId,corrected.Id,corrected.Amount);
   documents.Add(corrected);
  }
  if(input.Payments is not null&&!documents.Any(d=>d.Payments is not null))throw new RuleViolation("付款计划仅随合同明细金额纠正一并核对；本次合同金额没有变化。");
  if(documents.Count==0)throw new RuleViolation("没有需要保存的录入纠正。");
  return new(input.Kind,input.Id,initial.Number,input.Reason,input.Basis,documents);
 }
 // A new row has no linked shipments. Existing product/SKU snapshots can span the whole family.
 static bool ChangesLinkedIdentity(DocumentCorrectionEdit edit)=>!edit.Add&&(edit.ProductId!=Guid.Empty||edit.SpecificationId!=Guid.Empty||edit.ReplaceCustomization);
 static bool HasLineChange(DocumentCorrectionRow row)=>row.Added||row.Removed||row.CorrectedQuantity.HasValue||row.Description is not null||row.GroupName is not null||row.Commercial is not null||!SameIdentity(row.Before,row.After);
 static bool SameIdentity(DocumentLineIdentity a,DocumentLineIdentity b)=>a with{SpecificationJson="",ParameterSnapshot=""}==b with{SpecificationJson="",ParameterSnapshot=""}&&JsonEqual(a.SpecificationJson,b.SpecificationJson)&&JsonEqual(a.ParameterSnapshot,b.ParameterSnapshot);
 static bool JsonEqual(string a,string b)=>System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(a),System.Text.Json.Nodes.JsonNode.Parse(b));
 internal static bool PreviewIncludesAmounts(DocumentCorrectionDocument doc)=>doc.Totals is not null||doc.Amount.HasValue||doc.BeforeAmount.HasValue||doc.Payments is not null||doc.BeforePayments is not null||doc.Lines.Any(l=>l.Commercial is not null||l.BeforeCommercial is not null);
 internal static async Task ReadDocumentPreviewAsync(IWorkspace db,Actor viewer,DocumentCorrectionDocument doc)
 {
  var current=await LoadAsync(db,viewer,doc.Kind,doc.Id,false);
  if(PreviewIncludesAmounts(doc))await ReadCommercialAsync(db,viewer,current,true);
 }
 internal static async Task ReadPreviewAsync(IWorkspace db,Actor viewer,DocumentCorrectionPreview preview){foreach(var doc in preview.Documents)await ReadDocumentPreviewAsync(db,viewer,doc);}
}
