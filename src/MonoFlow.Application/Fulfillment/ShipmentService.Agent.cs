using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class ShipmentService
{
 internal static async Task<AgentShipmentPreview> PrepareAgentDraftAsync(IWorkspace db,Actor executor,ShipmentDraft draft)
 {
  await LockShipmentSourcesAsync(db,executor.CompanyId,null,draft);
  if(draft.Version!=0||await db.ShipmentAsync(executor.CompanyId,draft.Id) is not null)throw new RuleViolation("小易本次仅准备新增待发货单。");
  var source=await ResolveSourceAsync(db,executor,draft);ValidateDraft(draft,source,null);await ResolveLinesAsync(db,executor,draft,source);await ValidateContactSources(db,executor,draft,source,null);
  var s=source.Shipment;var lines=s.Lines.Select(l=>{var o=source.Orders?.Values.SelectMany(o=>o.Lines).SingleOrDefault(x=>x.Id==l.OrderItemId);return new AgentShipmentPreviewLine(l.OrderItemId,l.Position,l.ProductCode,l.ProductName,l.Unit,o?.Quantity??0,o?.ShippedQuantity??0,o?.RemainingQuantity??0,l.Quantity,o?.DeliveryDate,l.ParameterSnapshot){SourceOrderNumber=source.Orders?.Count>1?l.OrderNumber:null,Id=l.Id,LoanItemId=l.LoanItemId,ProductId=l.ProductId,SpecificationId=l.SpecificationId,GroupName=l.GroupName,SpecificationJson=l.SpecificationJson,Serials=l.Serials.Select(x=>x.Serial).ToArray()};}).ToList();
  return new(s.OrderId,s.OrderNumber,source.Order?.Version??0,s.CustomerName,executor.Id,executor.Name,draft.Date,draft.PlannedDate,draft.Recipient,draft.Phone,draft.Address,draft.AddressReason,draft.Carrier,draft.TrackingNo,s.Purpose=="sale"&&(await db.FulfillmentPolicyAsync(executor.CompanyId)).RequireSignedContract,await AllOrdersSigned(db,executor.CompanyId,source.Shipment.OrderIds()),lines){OverageReason=string.IsNullOrEmpty(draft.OverageReason)?null:draft.OverageReason,Title=draft.Title,RecipientContactId=draft.RecipientContactId,ShippingAddressId=draft.ShippingAddressId,SourceKind=s.SourceKind,Purpose=s.Purpose,LoanId=s.LoanId,LoanNumber=s.LoanNumber,LoanVersion=source.Loan?.Version??0};
 }
}
