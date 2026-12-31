using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class ContractService
{
 internal static AgentContractValues Values(ContractDraft d)=>new(d.Title,d.ExternalNumber,d.EffectiveFrom,d.EffectiveTo,d.Terms,d.Payments){SigningPartyId=d.SigningPartyId,Contact=d.Contact,CounterpartySigner=d.CounterpartySigner,CounterpartySignerTitle=d.CounterpartySignerTitle};
 internal static async Task<AgentContractUpdatePreview> PrepareAgentUpdateAsync(IWorkspace db,Actor executor,ContractDraft draft)
 {
  var old=await Load(db,executor,draft.Id,includeAmounts:false);
  if(old.IndependentDraft)
  {
   old=await Load(db,executor,draft.Id);ResourceAuthorization.For(old).Require(executor,"contract.write","contract.amount.read");
   AgentContractValues after;
   if(old.Status=="approved"||old.Status=="draft"&&IsMetadataChange(draft,old))after=Values(Draft(old)) with{Title=draft.Title,SigningParty=old.SigningParty,Contact=await ValidateMetadataChange(db,executor,draft,old)};
   else{await ValidateRentalAsync(db,executor,draft,old);var selected=await SigningPartyService.ResolveAsync(db,executor,draft,old);after=Values(draft) with{SigningPartyId=selected.Id,SigningParty=selected.Profile,Contact=await DocumentContactService.Resolve(db,executor,old.CustomerId,draft.Contact,old.BusinessContact)};}
   return new(old.Id,old.Number,old.Version,old.Revision,old.VersionId,Guid.Empty,"",0,old.CustomerName,old.OwnerId,old.OwnerName,executor.Id,executor.Name,old.Date,old.Amount,Values(Draft(old)) with{SigningParty=old.SigningParty},after,old.Lines.Select(l=>new AgentContractPreviewLine(l.Position,l.ProductCode,l.ProductName,l.Unit,l.Quantity,null,null,null,null,null,null,null,null,l.ParameterSnapshot){SpecificationJson=l.SpecificationJson}).ToList());
  }
  await db.LockOrderAsync(executor.CompanyId,SourceOrder(old));
  old=await Load(db,executor,draft.Id);
  ResourceAuthorization.For("contract",old.Access).Require(executor,"contract.write","contract.amount.read");
  if(old.OrderId!=draft.OrderId)throw new RuleViolation("已有合同不能更换订单。");
  SalesDocument order;AgentContractValues effective;
  if(old.Status=="approved"||old.Status=="draft"&&IsMetadataChange(draft,old))
  {
   var contact=await ValidateMetadataChange(db,executor,draft,old);
   order=await db.OrderAsync(executor.CompanyId,SourceOrder(old),false)??throw new RuleViolation("订单不存在。");
   effective=Values(Draft(old)) with{Title=draft.Title,SigningParty=old.SigningParty,Contact=contact};
  }
  else
  {
   await DocumentFlowService.EnsureEditableWithinAsync(db,executor,new("contract",old.Id,old.VersionId));
   order=await ValidateDraftAsync(db,executor,draft,old);var party=await SigningPartyService.ResolveAsync(db,executor,draft,old);
   effective=Values(draft) with{SigningPartyId=party.Id,SigningParty=party.Profile,Contact=await ContactAsync(db,executor,draft,order,old)};
  }
  var lines=draft.ReviewedOrderVersion.HasValue?order.Lines:old.Lines;
  return new(old.Id,old.Number,old.Version,old.Revision,old.VersionId,SourceOrder(old),old.OrderNumber,order.Version,old.CustomerName,old.OwnerId,old.OwnerName,executor.Id,executor.Name,old.Date,draft.ReviewedOrderVersion.HasValue?draft.Amount:old.Amount!.Value,Values(Draft(old)) with{SigningParty=old.SigningParty},effective,lines.OrderBy(l=>l.Position).Select(l=>new AgentContractPreviewLine(l.Position,l.ProductCode,l.ProductName,l.Unit,l.Quantity,l.UnitPrice,l.DiscountPercent,l.TaxRate,l.AllocatedDiscount,l.Net,l.Tax,l.Gross,l.DeliveryDate,l.ParameterSnapshot){GroupName=l.GroupName,SpecificationJson=l.SpecificationJson,GrossUnitPrice=l.GrossUnitPrice}).ToList()){OrderReview=draft.ReviewedOrderVersion.HasValue?new(old.Amount,old.Lines,order.Lines):null};
 }
}
