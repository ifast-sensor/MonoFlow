using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class ContractService
{
 internal static async Task<AgentContractPreview> PrepareAgentDraftAsync(IWorkspace db,Actor executor,ContractDraft draft)
 {
  if(draft.IndependentRental)return await PrepareRentalAgentDraftAsync(db,executor,draft);
  await db.LockOrderAsync(executor.CompanyId,draft.OrderId);
  if(draft.Version!=0||await db.ContractAsync(executor.CompanyId,draft.Id) is not null)throw new RuleViolation("小易本次仅准备新增合同草稿。");
  var order=await ValidateDraftAsync(db,executor,draft,null);
  var access=DocumentOwners.Access(executor,draft.OwnerId);
  foreach(var code in new[]{"contract.view","contract.write","contract.amount.read"})executor.Require(code,access);
  var party=await SigningPartyService.ResolveAsync(db,executor,draft,null);var owner=await DocumentOwners.ResolveAsync(db,executor,draft.OwnerId);
  return new(order.Id,order.Number,order.Version,order.CustomerName,executor.Id,executor.Name,draft.Date,draft.Title,draft.ExternalNumber,draft.EffectiveFrom,draft.EffectiveTo,draft.Terms,order.Currency,order.Gross!.Value,draft.Payments,order.Lines.OrderBy(l=>l.Position).Select(l=>new AgentContractPreviewLine(l.Position,l.ProductCode,l.ProductName,l.Unit,l.Quantity,l.UnitPrice,l.DiscountPercent,l.TaxRate,l.AllocatedDiscount,l.Net,l.Tax,l.Gross,l.DeliveryDate,l.ParameterSnapshot){GroupName=l.GroupName,SpecificationJson=l.SpecificationJson,GrossUnitPrice=l.GrossUnitPrice}).ToList()){SigningPartyId=party.Id,SigningParty=party.Profile,Contact=await ContactAsync(db,executor,draft,order,null),CounterpartySigner=draft.CounterpartySigner,CounterpartySignerTitle=draft.CounterpartySignerTitle,OwnerId=owner.Id,OwnerName=owner.Name,DifferentOrderOwnerName=order.OwnerId==owner.Id?null:order.OwnerName};
 }
}
