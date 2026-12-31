using MonoFlow.Domain;
namespace MonoFlow.Application;
// 来源仅在新建时选择；明细分别记录来源行和发货行，避免混用标识。
public sealed class ShipmentDraft
{
 public Guid Id{get;set;}=Guid.NewGuid();public long Version{get;set;}
 public string SourceKind{get;set;}="order";public Guid? OrderId{get;set;}public Guid? LoanId{get;set;}public Guid CustomerId{get;set;}public Guid OwnerId{get;set;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public string? Title{get;set;}
 public string Purpose{get;set;}="sale";
 public DateOnly Date{get;set;}=BusinessDate.Today;public DateOnly? PlannedDate{get;set;}
 public Guid? RecipientContactId{get;set;}public Guid? ShippingAddressId{get;set;}
 public string Recipient{get;set;}="";public string Phone{get;set;}="";public string Address{get;set;}="";public string AddressReason{get;set;}="";public string Carrier{get;set;}="";public string TrackingNo{get;set;}="";
 public string OverageReason{get;set;}="";
 public List<ShipmentLineDraft> Lines{get;set;}=[];
 public Guid[] OrderIds()=>(Lines??[]).Select(l=>l.OrderId).Append(OrderId).OfType<Guid>().Distinct().Order().ToArray();
}
public sealed class ShipmentLineDraft
{
 public Guid Id{get;set;}=Guid.NewGuid();public Guid? OrderId{get;set;}public Guid? OrderItemId{get;set;}public Guid? LoanItemId{get;set;}public Guid ProductId{get;set;}public Guid? SpecificationId{get;set;}
 public List<SpecificationValue>? CustomSpecifications{get;set;}
 public decimal Quantity{get;set;}public List<string> Serials{get;set;}=[];
}
public sealed class ShipmentQuery:ListQuery
{
 public bool ActiveFirst{get;set;}
 public string Status{get;set;}="all";public string SourceKind{get;set;}="all";public string Purpose{get;set;}="all";public Guid? OrderId{get;set;}public Guid? LoanId{get;set;}public Guid? CustomerId{get;set;}
 public override void Validate(){base.Validate();if(CustomerId==Guid.Empty)throw new RuleViolation("客户筛选条件无效。");if(Status is not ("all" or "draft" or "posted" or "received" or "cancelled")||SourceKind is not ("all" or "order" or "loan" or "direct")||Purpose!="all"&&!ShipmentPurposes.Contains(Purpose))throw new RuleViolation("发货筛选条件无效。");}
}
// 后补订单整单关联，每条发货行明确对应订单行，不重新登记发货。
public sealed record ShipmentOrderLink(Guid Id,long Version,Guid OrderId,long OrderVersion,Dictionary<Guid,Guid> Lines,string Reason,Guid Key);
public sealed record ShipmentAdvanceRelease(Guid Id,long Version,string Reason,Guid Key);
public sealed record ShipmentAction(Guid Id,long Version,Guid Key,DateOnly Date,string Note="",Guid? AttachmentId=null){public string? FlowTransition{get;init;}}
public sealed record ShipmentCorrectionInput(Guid Id,long Version,Guid Key,string Reason,bool NotActuallyShipped,Dictionary<Guid,decimal> Quantities){public string? FlowTransition{get;init;}}
public sealed record DeliveryAssignment(Guid OrderId,long Version,Guid Key,Guid[] Users,string Reason);
public sealed record OrderContractLink(Guid? Id,string? Number,string? Status,bool CanDraft);
public sealed record SourceOrderLink(Guid Id,string Number,string Status);
public sealed class ContractDraft
{
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public Guid? OwnerId{get;set;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]public bool IndependentRental{get;set;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]public Guid CustomerId{get;set;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public List<QuoteLineInput>? Lines{get;set;}
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public long? ReviewedOrderVersion{get;set;}
 public Guid? SigningPartyId{get;set;}public bool RefreshSigningParty{get;set;}
 public decimal? Amount{get;set;}public string AmountReason{get;set;}="";
 public BillingSnapshot? Billing{get;set;}
 public ContactSnapshot? Contact{get;set;}public string CounterpartySigner{get;set;}="";public string CounterpartySignerTitle{get;set;}="";
 public Guid Id{get;set;}=Guid.NewGuid();public Guid OrderId{get;set;}public long Version{get;set;}public DateOnly Date{get;set;}=BusinessDate.Today;public string Title{get;set;}="";public string ExternalNumber{get;set;}="";public string Terms{get;set;}="";public DateOnly? EffectiveFrom{get;set;}public DateOnly? EffectiveTo{get;set;}public List<PaymentMilestone> Payments{get;set;}=[];
}
// BodyPdfFileId is server-derived on approve and ignored by every other action's write.
public sealed record ContractAction(Guid Id,long Version,Guid Key,DateOnly? SignedDate=null,Guid? FileId=null){public string? FlowTransition{get;init;}public bool SettlementChecked{get;init;}public Guid? BodyPdfFileId{get;init;}}
public sealed class BusinessListQuery:ListQuery{
 public string InvoiceStatus{get;set;}="all";
 public string CollectionStatus{get;set;}="all";
 [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<Actor>? ReceiptAudience{get;set;}
 public bool ActiveFirst{get;set;}public Guid? CustomerId{get;set;}public string BusinessKind{get;set;}="all";public string ExternalNumber{get;set;}="";public string FileSha256{get;set;}="";public string Status{get;set;}="all";public Guid? OrderId{get;set;}public override void Validate(){base.Validate();if(CustomerId==Guid.Empty||BusinessKind!="all"&&!ContractKinds.Contains(BusinessKind))throw new RuleViolation("合同筛选条件无效。");if(Status is not ("all" or "draft" or "posted" or "received" or "cancelled" or "approved" or "signed" or "archived" or "terminated"))throw new RuleViolation("无效的单据状态。");}}
public partial interface IWorkspace
{
 Task SaveBillingAsync(string table,Guid company,Guid id,BillingSnapshot? value,DateOnly? poDate=null);
 Task LockOrderAsync(Guid company,Guid order);
 Task<PageResult<SalesDocument>> DeliverySourcesAsync(Actor actor,ListQuery query,Guid? customer=null);
 Task AssignDeliveryAsync(Actor actor,SalesDocument order,DeliveryAssignment command);
 Task<FulfillmentPolicy> FulfillmentPolicyAsync(Guid company);
 Task SaveFulfillmentPolicyAsync(Actor actor,FulfillmentPolicy policy);
 Task<bool> HasEffectiveSignedContractAsync(Guid company,Guid order);
 Task<Shipment?> ShipmentAsync(Guid company,Guid id);
 Task<PageResult<Shipment>> ShipmentPageAsync(IReadOnlyList<Actor> audience,ShipmentQuery query);
 Task LockShipmentAsync(Guid company,Guid id);
 Task<Dictionary<Guid,decimal>> LoanShippedQuantitiesAsync(Guid company,Guid loan);
 Task<bool> HasLoanShipmentsAsync(Guid company,Guid loan);
 Task SaveShipmentAsync(Actor actor,ShipmentDraft input,Shipment resolved,Shipment? previous);
 Task ReleaseShipmentOverageAsync(Actor actor,Shipment shipment,IReadOnlyList<ShipmentOverageLine> lines);
 Task ReleaseShipmentAdvanceAsync(Actor actor,Shipment shipment,string reason);
 Task LinkShipmentOrderAsync(Actor actor,Shipment shipment,SalesDocument order,ShipmentOrderLink input);
 Task ShipmentActionAsync(Actor actor,Shipment shipment,string action,ShipmentAction command,IReadOnlyList<ShipmentOverageLine> overages);
 Task CorrectShipmentAsync(Actor actor,Shipment shipment,ShipmentCorrectionInput input);
 Task<IReadOnlyList<ShipmentCorrection>> ShipmentCorrectionsAsync(Guid company,Guid id);
 Task<OrderContractLink?> MainContractLinkAsync(Actor actor,Guid order);
 Task<SourceOrderLink?> SourceOrderLinkAsync(Actor actor,Guid order);
 Task<bool> HasContractAsync(Guid company,Guid order);
 Task<bool> ApprovedContractLinesChangedAsync(Guid company,Guid order);
 Task<Contract?> ContractAsync(Guid company,Guid id,int? revision=null,bool amounts=true);
 Task<PageResult<Contract>> ContractPageAsync(Actor actor,BusinessListQuery query);
 Task<IReadOnlyList<ContractRevision>> ContractRevisionsAsync(Guid company,Guid id);
 Task CorrectContractMetadataAsync(Actor actor,Contract contract,string title,ContactSnapshot contact);
 Task SaveContractAsync(Actor actor,ContractDraft input,SalesDocument order,Contract? previous);
 Task SaveRentalContractAsync(Actor actor,ContractDraft input,Customer customer,IReadOnlyList<SalesLine> lines,Contract? previous);
 Task ContractActionAsync(Actor actor,Contract contract,string action,ContractAction command);
 Task<IReadOnlyList<ContractFile>> ContractFilesAsync(Guid company,Guid contract,Guid version);
 Task<ContractFile?> ContractFileAsync(Guid company,Guid id,bool data);
 // The pinned id only ever comes off an authorized contract_versions row, so company scope is the whole check.
 Task<ContractApprovedBody?> ContractApprovedBodyFileAsync(Guid company,Guid fileId);
}
