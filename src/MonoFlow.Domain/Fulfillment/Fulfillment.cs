namespace MonoFlow.Domain;
public sealed class Shipment
{
 public static string StatusLabel(string status)=>status switch{"draft"=>"待发货","posted"=>"已发货","received"=>"已签收","cancelled"=>"已取消",_=>status};
 public Guid Id{get;set;}=Guid.NewGuid();public Guid CompanyId{get;set;}public Guid? OrderId{get;set;}public Guid? LoanId{get;set;}public string SourceKind{get;set;}="order";public string Purpose{get;set;}="sale";public string LoanNumber{get;set;}="";public Guid CustomerId{get;set;}public Guid OwnerId{get;set;}
 public string Number{get;set;}="";public string OrderNumber{get;set;}="";public string CustomerName{get;set;}="";public string Status{get;set;}="draft";public long Version{get;set;}
 public string OriginalSourceKind{get;set;}="";public string AdvanceReason{get;set;}="";public Guid? AdvanceApprovedBy{get;set;}public DateTime? AdvanceApprovedAt{get;set;}public long? AdvanceApprovedVersion{get;set;}
 public bool AdvanceApproved=>SourceKind=="direct"&&Purpose=="sale"&&AdvanceApprovedVersion==Version;
 public string QuantitySummary{get;set;}="";public string Title{get;set;}="";
 [System.Text.Json.Serialization.JsonIgnore] public string BusinessTitle{get;set;}="";
 public string FormatBusinessTitle(string title)=>!string.IsNullOrWhiteSpace(Title)?Title:OrderId.HasValue?title:string.Join(" · ",new[]{title,ShipmentPurposes.Label(LoanId.HasValue?"loan":Purpose)}.Where(x=>x.Length>0));
 public string OverageReason{get;set;}="";
 public long? OverageApprovedVersion{get;set;}
 public bool FullyCorrected{get;set;}
 public DateOnly Date{get;set;}=BusinessDate.Today;public DateOnly? PlannedDate{get;set;}public DateOnly? ShippedDate{get;set;}public DateOnly? ReceivedDate{get;set;}
 public Guid? RecipientContactId{get;set;}public Guid? ShippingAddressId{get;set;}
 public string Recipient{get;set;}="";public string Phone{get;set;}="";public string Address{get;set;}="";public string AddressReason{get;set;}="";public string Carrier{get;set;}="";public string TrackingNo{get;set;}="";public string ReceivedBy{get;set;}="";
 public IReadOnlySet<Guid> DeliveryUsers{get;set;}=new HashSet<Guid>();public List<ShipmentLine> Lines{get;set;}=[];
 public HashSet<Guid> BusinessUsers {get;set;}=[];
 public Guid CreatedBy{get;set;}
 public IReadOnlyList<ShipmentSourceOrder> SourceOrders{get;private set;}=[];
 public void SetSourceOrders(IEnumerable<ShipmentSourceOrder> sources)
 {
  SourceOrders=sources.OrderBy(o=>o.OrderId!=OrderId).ThenBy(o=>o.Number,StringComparer.Ordinal).ToArray();
  if(SourceOrders.Count>0)OrderNumber=string.Join("、",SourceOrders.Select(o=>o.Number));
 }
 public Guid[] OrderIds()=>Lines.Select(l=>l.OrderId).Append(OrderId).OfType<Guid>().Distinct().Order().ToArray();
 public IReadOnlyList<ResourceAccess>? AdditionalOrderAccess{get;set;}
 public ResourceAccess Access=>new(CompanyId,OwnerId,BusinessUsers,DeliveryUsers){AdditionalSources=AdditionalOrderAccess};
 public bool CanDelete(Actor actor)=>ResourceAuthorization.For(this).Can(actor,"shipment.delete");
 public bool CanView(Actor actor)=>ResourceAuthorization.For(this).Can(actor,"shipment.view");
}
public sealed class ShipmentLine
{
 public Guid Id{get;set;}=Guid.NewGuid();public Guid? OrderId{get;set;}public string OrderNumber{get;set;}="";public Guid? OrderItemId{get;set;}public Guid? LoanItemId{get;set;}public Guid ProductId{get;set;}public Guid? SpecificationId{get;set;}public int Position{get;set;}public string ProductCode{get;set;}="";public string ProductName{get;set;}="";public string Brand {get;set;}="";
    public string Manufacturer {get;set;}="";
    public string GroupName {get;set;}="";public string Unit{get;set;}="";public string SpecificationJson {get;set;}="{}";public string ParameterSnapshot{get;set;}="[]";
 public decimal Quantity{get;set;}public decimal ApprovedOverage{get;set;}public decimal Corrected{get;set;}public decimal Effective=>Quantity-Corrected;
 public List<ShipmentSerial> Serials{get;set;}=[];
}
public sealed class ShipmentSerial
{
 public Guid Id{get;set;}=Guid.NewGuid();public Guid ShipmentItemId{get;set;}public int Position{get;set;}public string Serial{get;set;}="";
}
public sealed class ShipmentCorrection
{
 public Guid Id{get;set;}public DateTime At{get;set;}public string Actor{get;set;}="";public string Reason{get;set;}="";public Guid ShipmentItemId{get;set;}public decimal Quantity{get;set;}
}
public sealed class FulfillmentPolicy{public bool RequireSignedContract{get;set;}public long Version{get;set;}=1;}
public static class ContractKinds
{
 public static bool Contains(string value)=>value is "sale" or "rental" or "other";
 public static string Label(string value)=>value switch{"sale"=>"销售合同","rental"=>"租赁合同",_=>"其他合同"};
}
public sealed class Contract : ContactDocument
{
 public ContractBalance? Balance{get;set;}
 public InvoiceBalance? Invoices{get;set;}
 public bool IndependentDraft{get;set;}public bool DirectArchive=>OrderId is null&&!IndependentDraft;public string BusinessKind{get;set;}="other";
 public Guid Id{get;set;}=Guid.NewGuid();public Guid CompanyId{get;set;}public Guid OwnerId{get;set;}public Guid? OrderId{get;set;}public Guid CustomerId{get;set;}public string CustomerName{get;set;}="";public string OwnerName{get;set;}="";public string HandlerName{get;set;}="";public string HandlerPhone{get;set;}="";public string HandlerEmail{get;set;}="";public string OrderNumber{get;set;}="";public string Number{get;set;}="";public string Title{get;set;}="";public string ExternalNumber{get;set;}="";
 public long Version{get;set;}public long SourceOrderVersion{get;set;}public int Revision{get;set;}public Guid VersionId{get;set;}public string Status{get;set;}="draft";public DateOnly Date{get;set;}=BusinessDate.Today;public DateOnly? EffectiveFrom{get;set;}public DateOnly? EffectiveTo{get;set;}public DateOnly? SignedDate{get;set;}public Guid? SignedFileId{get;set;}
 public string SigningPartyName{get;set;}="";
 public Guid? SigningPartyId{get;set;}public string? SigningPartyJson{get;set;}public SigningPartyProfile? SigningParty=>SigningPartyJson is null?null:System.Text.Json.JsonSerializer.Deserialize<SigningPartyProfile>(SigningPartyJson);public Guid? BodyOutputId{get;set;}public Guid? ApprovedBodyFileId{get;set;}
 // Pinned at approval from the selected output or from an uploaded PDF original. Null on versions approved
 // before migration 101 and on bodies that have no immutable carrier at all (typed terms, Word original).
 public Guid? ApprovedBodyPdfFileId{get;set;}
 // Compare the selected immutable output snapshot, not the document version (contacts also bump it).
 public string? BodyTitle{get;set;}public bool BodyTitleNeedsReview=>BodyOutputId.HasValue&&BodyTitle is not null&&BodyTitle!=Title;
 public bool TitleEditable=>!DirectArchive&&Status is "draft" or "approved";
 public string CounterpartySigner{get;set;}="";public string CounterpartySignerTitle{get;set;}="";
 public bool DraftOrderSource{get;set;}
 public bool OrderLinesChanged{get;set;}
 public string OrderStatus{get;set;}="";public DateTime? CancelledAt{get;set;}public string? CancelReason{get;set;}
 public string AmountReason{get;set;}="";public decimal? Amount{get;set;}public string? Terms{get;set;}public List<PaymentMilestone> Payments{get;set;}=[];public List<SalesLine> Lines{get;set;}=[];public HashSet<Guid> BusinessUsers {get;set;}=[];
 public ResourceAccess Access=>new(CompanyId,OwnerId,BusinessUsers);
}
public sealed class PaymentMilestone{public decimal? Percentage{get;set;}public int Position{get;set;}public string Label{get;set;}="";public string Trigger{get;set;}="签署后";public DateOnly? DueDate{get;set;}public decimal Amount{get;set;}}
public sealed class ContractFile:IStoredFileContent{public Guid FileId{get;set;}public Guid Id{get;set;}public Guid ContractId{get;set;}public Guid VersionId{get;set;}public string Name{get;set;}="";public string ContentType{get;set;}="";public string Sha256{get;set;}="";public long Size{get;set;}public DateTime CreatedAt{get;set;}public byte[] Data{get;set;}=[];}
public sealed record ContractApprovedBody(Guid FileId,string Name,string ContentType);
public sealed record ContractRevision(Guid Id,int Revision,string Status,DateOnly? SignedDate);
public static class ContractRules
{
 public const int TermsMaxLength=60000;
 public const string BodyTitleReviewMessage="标题已更新，请重新生成并核对、选用合同正文后再批准或签署；历史文件保持不变。";
 public static void Terms(string? text,ICollection<string>? problems=null)
 {
  if(text?.Length>TermsMaxLength){var message=$"合同正文当前 {text.Length} 个字符，最多 {TermsMaxLength} 个字符。请保留关键约定并精简正文后重试，不要重复提交相同的超长内容。";if(problems is null)throw new RuleViolation(message,"text_too_long");problems.Add(message);}
 }
 public static void Payments(IReadOnlyList<PaymentMilestone> items,decimal total,ICollection<string>? problems=null)
 {
  if(items.Count is <1 or >20){Rules.Fail(problems,"请填写 1～20 个付款节点。");return;}
  if(items.Any(x=>x.Percentage.HasValue)){
   if(items.Any(x=>x.Percentage is null or <=0 or >100)||items.Sum(x=>x.Percentage)!=100)
    Rules.Fail(problems,"比例付款节点须全部填写比例且合计为 100%。");
   else{
    decimal used=0;
    for(var i=0;i<items.Count;i++){
     var value=i==items.Count-1?total-used:PricingCalculator.Round(total*items[i].Percentage!.Value/100);
     items[i].Amount=value;used+=value;
    }
   }
  }
  // Milestones are indexed in the message: a batch of them used to report one defect per attempt.
  for(var i=0;i<items.Count;i++){var x=items[i];var at=$"第 {i+1} 个";Rules.Required(x.Label,at+"付款节点名称",100,problems);if(x.Trigger is not ("签署后" or "发货前" or "验收后" or "约定日期" or "其他")||x.Amount<=0||x.Amount>total||PricingCalculator.Round(x.Amount)!=x.Amount)Rules.Fail(problems,at+"付款节点的触发条件或金额无效。");if(x.Trigger=="约定日期"&&x.DueDate is null)Rules.Fail(problems,at+"付款节点选择了约定日期，须填写付款日期。");}
  if(items.Sum(x=>x.Amount)!=total)Rules.Fail(problems,"付款节点金额合计须等于合同金额。");
 }
}

public static class ShipmentPurposes
{
 public static bool Contains(string value)=>value is "sale" or "loan" or "sample" or "gift" or "repair" or "other";
 public static string Label(string value)=>value switch{"sale"=>"销售","loan"=>"租借","sample"=>"送样","gift"=>"赠送","repair"=>"维修","other"=>"其他",_=>value};
 public static string SourceLabel(string value)=>value switch{"order"=>"订单发货","loan"=>"租借发货","direct"=>"直接发货",_=>value};
}

public sealed record ShipmentSourceOrder(Guid ShipmentId,Guid OrderId,string Number);
