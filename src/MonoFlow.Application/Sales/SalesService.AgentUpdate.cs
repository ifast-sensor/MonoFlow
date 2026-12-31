using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class SalesService
{
 internal static async Task<CommercialUpdatePreview> PrepareAgentUpdateAsync(IWorkspace db,Actor a,string kind,CommercialDraft input)
 {
  var old=await Load(db,a,input.Id,kind=="order");ResourceAuthorization.For(kind,old.Access).Require(a,kind+".write",kind+".amount.read");
  if(kind=="order"&&old.Status=="confirmed")return await PreviewConfirmedOrder(db,a,old,(OrderDraft)input);
  ValidateCommercialDraft(input,old,kind);
  await DocumentFlowService.EnsureEditableWithinAsync(db,a,new(kind,old.Id,kind=="quotation"?old.VersionId:null));
  if(input.Date!=old.Date)throw new RuleViolation("小易修改草稿不更改单据日期。");
  Customer customer;List<SalesLine> lines;PricingTotals totals;bool review;
  var contactOnly=kind=="order"&&OnlyContact(input,old);
  if(contactOnly){customer=await db.CustomerAsync(a.CompanyId,old.CustomerId)??throw new RuleViolation("客户不存在。");DocumentContacts.Resolve(customer,input.Contact,old.BusinessContact);lines=old.Lines;totals=new(old.OriginalGross!.Value,old.Net!.Value,old.Tax!.Value,old.Gross!.Value);review=old.NeedsReview;}
  else (customer,lines,totals,review)=await BuildCommercial(db,a,input,old,old.Access,kind);
  var before=new CommercialUpdateValues(old.ValidUntil,old.Terms??"",old.DiscountReason??"",old.NegotiatedGross,new(old.OriginalGross!.Value,old.Net!.Value,old.Tax!.Value,old.Gross!.Value),old.NeedsReview,old.ReviewedBy is not null,old.Lines,old.Title){Contact=old.BusinessContact,PriceBasis=old.PriceBasis==PricingCalculator.Exclusive?null:old.PriceBasis};
  var after=new CommercialUpdateValues(input is QuoteDraft q?q.ValidUntil:null,input.Terms,input.DiscountReason,input.NegotiatedGross,totals,review,contactOnly&&old.ReviewedBy is not null,lines,input.Title){Contact=DocumentContacts.Resolve(customer,input.Contact,old.BusinessContact),PriceBasis=input.PriceBasis==PricingCalculator.Exclusive?null:input.PriceBasis};
  return new(kind,old.Id,old.Number,old.Version,old.Revision,old.VersionId,old.CustomerId,old.CustomerCode,old.CustomerName,customer.Version,old.OwnerId,old.OwnerName,a.Id,a.Name,old.Date,old.Currency,old.Recipient,old.Phone,old.ShippingAddress,old.CustomerPo,old.DeliveryInstructions,before,after);
 }
}
