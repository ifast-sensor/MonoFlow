using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class SalesService
{
 internal static async Task<AgentQuotePreview> PrepareAgentDraftAsync(IWorkspace db,Actor a,string kind,CommercialDraft input)
 {
  if(kind is not ("quotation" or "order")||input.Id==Guid.Empty||input.Version!=0)throw new RuleViolation("仅支持准备新建报价或订单草稿。");
  var access=DocumentOwners.Access(a,input.OwnerId);a.Require(kind+".view",access);a.Require(kind+".write",access);a.Require(kind+".amount.read",access);a.Require("product.price.read");
  BusinessExecutor.NumberingDate(input.Date);
  var owner=await DocumentOwners.ResolveAsync(db,a,input.OwnerId);input.OwnerId=owner.Id;
  if(input is QuoteDraft q&&(q.ValidUntil<input.Date))throw new RuleViolation("报价有效期不能早于报价日期。");
  var (customer,lines,totals,review)=await BuildCommercial(db,a,input,null,access,kind);
  var title=SalesTitles.Resolve(input.Title,customer.Name,lines);
  var address=customer.Addresses.FirstOrDefault(x=>x.Active&&x.DefaultShipping);var contact=customer.Contacts.FirstOrDefault(x=>x.Active&&x.Primary);
  return new(kind,owner.Id,owner.Name,customer.Id,customer.Code,customer.Name,customer.Version,input.Date,input is QuoteDraft quote?quote.ValidUntil:null,address?.Recipient??contact?.Name??"",address?.Phone??contact?.Phone??"",address?.Line??"",input.Terms,input.DiscountReason,input.NegotiatedGross,totals,review,lines){PriceBasis=input.PriceBasis==PricingCalculator.Exclusive?null:input.PriceBasis,Contact=DocumentContacts.Resolve(customer,input.Contact),Title=string.IsNullOrEmpty(title)?null:title,ExecutorId=a.Id,ExecutorName=a.Name};
 }
}
