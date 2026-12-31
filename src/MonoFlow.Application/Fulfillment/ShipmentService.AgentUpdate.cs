using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class ShipmentService
{
 internal static AgentShipmentValues Values(ShipmentDraft d)=>new(d.PlannedDate,d.Recipient,d.Phone,d.Address,d.AddressReason,d.Carrier,d.TrackingNo){RecipientContactId=d.RecipientContactId,ShippingAddressId=d.ShippingAddressId,Purpose=d.Purpose,Title=d.Title,OverageReason=string.IsNullOrEmpty(d.OverageReason)?null:d.OverageReason};
 internal static async Task<AgentShipmentUpdatePreview> PrepareAgentUpdateAsync(IWorkspace db,Actor executor,ShipmentDraft draft)
 {
  var old=await Load(db,executor,draft.Id);await LockShipmentSourcesAsync(db,executor.CompanyId,old,draft);old=await Load(db,executor,draft.Id);
  await DocumentFlowService.EnsureEditableWithinAsync(db,executor,new("shipment",old.Id));
  var source=await ResolveSourceAsync(db,executor,draft,old);ValidateDraft(draft,source,old);await ResolveLinesAsync(db,executor,draft,source,old);await ValidateContactSources(db,executor,draft,source,old);
  var rows=old.Lines.Select(x=>x.Id).Union(source.Shipment.Lines.Select(x=>x.Id)).Select(id=>
  {
   var before=old.Lines.SingleOrDefault(x=>x.Id==id);var after=source.Shipment.Lines.SingleOrDefault(x=>x.Id==id);var l=after??before!;var o=source.Orders?.Values.SelectMany(o=>o.Lines).SingleOrDefault(x=>x.Id==l.OrderItemId);
   return new AgentShipmentUpdateLine(l.OrderItemId,l.Position,l.ProductCode,l.ProductName,l.Unit,o?.Quantity??0,o?.ShippedQuantity??0,o?.RemainingQuantity??0,before?.Quantity,after?.Quantity,o?.DeliveryDate,l.ParameterSnapshot){SourceOrderNumber=source.Orders?.Count>1||old.OrderIds().Length>1?l.OrderNumber:null,Id=l.Id,LoanItemId=l.LoanItemId,ProductId=l.ProductId,SpecificationId=l.SpecificationId,GroupName=l.GroupName,SpecificationJson=l.SpecificationJson,BeforeSpecificationJson=before?.SpecificationJson,BeforeSerials=before?.Serials.Select(x=>x.Serial).ToArray()??[],AfterSerials=after?.Serials.Select(x=>x.Serial).ToArray()??[]};
  }).ToList();
  return new(old.Id,old.Number,old.Version,old.OrderId,source.Shipment.OrderNumber,source.Order?.Version??0,old.CustomerName,executor.Id,executor.Name,old.Date,Values(Draft(old)),Values(draft),source.Shipment.Purpose=="sale"&&(await db.FulfillmentPolicyAsync(executor.CompanyId)).RequireSignedContract,await AllOrdersSigned(db,executor.CompanyId,source.Shipment.OrderIds()),rows){SourceKind=old.SourceKind,LoanId=old.LoanId,LoanNumber=old.LoanNumber,LoanVersion=source.Loan?.Version??0};
 }
}
