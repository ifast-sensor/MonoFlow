using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class ContractService
{
 internal static async Task<AgentContractPreview> PrepareRentalAgentDraftAsync(IWorkspace db,Actor a,ContractDraft draft)
 {
  if(draft.Version!=0||await db.ContractAsync(a.CompanyId,draft.Id) is not null)throw new RuleViolation("本次仅准备新增合同草稿。");
  var data=await ValidateRentalAsync(db,a,draft,null);var party=await SigningPartyService.ResolveAsync(db,a,draft,null);var owner=await DocumentOwners.ResolveAsync(db,a,draft.OwnerId);
  return new(Guid.Empty,"",0,data.Customer.Name,a.Id,a.Name,draft.Date,draft.Title,draft.ExternalNumber,draft.EffectiveFrom,draft.EffectiveTo,draft.Terms,"CNY",draft.Amount,draft.Payments,data.Lines.Select(l=>new AgentContractPreviewLine(l.Position,l.ProductCode,l.ProductName,l.Unit,l.Quantity,null,null,null,null,null,null,null,null,l.ParameterSnapshot){SpecificationJson=l.SpecificationJson,GroupName=l.GroupName}).ToList())
  {IndependentRental=true,CustomerId=data.Customer.Id,SigningPartyId=party.Id,SigningParty=party.Profile,Contact=await DocumentContactService.Resolve(db,a,draft.CustomerId,draft.Contact,ContactSnapshot.Empty),CounterpartySigner=draft.CounterpartySigner,CounterpartySignerTitle=draft.CounterpartySignerTitle,OwnerId=owner.Id,OwnerName=owner.Name};
 }
 // 租赁标的是设备清单，不把设备售价当租金；租金总额及付款约定仍由合同保存。
 internal static async Task<(Customer Customer,List<SalesLine> Lines)> ValidateRentalAsync(IWorkspace db,Actor a,ContractDraft input,Contract? old)
 {
  if(!input.IndependentRental||input.OrderId!=Guid.Empty||old is not null&&(!old.IndependentDraft||old.CustomerId!=input.CustomerId))throw new RuleViolation("独立租赁合同不能更换来源或客户。");
  ResourceAuthorization.For("contract",old?.Access??DocumentOwners.Access(a,input.OwnerId)).Require(a,"contract.view","contract.write","contract.amount.read");
  if(old is null){var owner=await DocumentOwners.ResolveAsync(db,a,input.OwnerId??a.Id);input.OwnerId=owner.Id;}
  else DocumentOwners.EnsureUnchanged(input.OwnerId,old.OwnerId);
  if(old is null){if(input.Id==Guid.Empty||input.Version!=0)throw new RuleViolation("合同标识或版本无效。");BusinessExecutor.NumberingDate(input.Date);}
  else{BusinessExecutor.Version(old.Version,input.Version);BusinessExecutor.State(old.Status,"draft");if(input.Date!=old.Date)throw new RuleViolation("该修订版日期不能直接修改。");await DocumentFlowService.EnsureEditableWithinAsync(db,a,new("contract",old.Id,old.VersionId));}
  var customer=await CustomerActivityService.ReadCustomerWithinAsync(db,a,input.CustomerId);if(!customer.Active)throw new RuleViolation("客户已停用。");
  var problems=new List<string>();Rules.Required(input.Title,"合同标题",160,problems);Rules.Length(input.ExternalNumber,100,problems,"对方合同号");ContractRules.Terms(input.Terms,problems);Rules.Length(input.CounterpartySigner,80,problems,"对方签署人");Rules.Length(input.CounterpartySignerTitle,100,problems,"签署人职务");input.Billing?.Validate(problems);
  if(input.EffectiveFrom is not null&&input.EffectiveTo<input.EffectiveFrom)problems.Add("合同结束日期不能早于开始日期。");
  if(input.Amount is {} amount&&(amount<=0||amount!=PricingCalculator.Round(amount)))problems.Add("合同约定总额须为正数且保留两位小数；未约定可留空。");
  if(input.Payments.Count>0){if(input.Amount is null)problems.Add("填写付款节点时须填写合同约定总额。");else ContractRules.Payments(input.Payments,input.Amount.Value,problems);}
  if(input.Lines is null||input.Lines.Count is <1 or >100)throw new RuleViolation("请填写 1～100 行租赁物件。");
  if(input.Lines.Select(l=>l.Id).Distinct().Count()!=input.Lines.Count)problems.Add("明细标识不能重复。");
  var lines=new List<SalesLine>();a.Require("product.view");
  foreach(var line in input.Lines)
  {
   var p=await db.ProductAsync(a.CompanyId,line.ProductId,false)??throw new RuleViolation("租赁产品不存在。");
   if(!p.Active||p.Kind!=ProductKinds.Goods)problems.Add("租赁物件须选择启用的实物产品。");
   if(line.Id==Guid.Empty||!QuantityRules.Valid(line.Quantity,p.Unit))problems.Add("租赁物件标识或数量无效。");
   if(line.UnitPrice!=0||line.GrossUnitPrice is not null||line.DiscountPercent!=0)problems.Add("租赁物件只记录规格与数量，租金填写合同总额和付款约定，不填写设备售价。");
   Rules.Length(line.Description,2000,problems,"明细说明");Rules.Length(line.GroupName,80,problems,"明细分组");
   var previous=old?.Lines.SingleOrDefault(l=>l.Id==line.Id&&l.ProductId==line.ProductId);
   var spec=await SalesService.ResolveSpecification(db,a,p,line,previous);
   lines.Add(new(){Id=line.Id,ProductId=p.Id,Position=lines.Count+1,ProductCode=previous?.ProductCode??p.Code,ProductName=previous?.ProductName??p.Name,Kind=p.Kind,Unit=p.Unit,Quantity=line.Quantity,Brand=previous?.Brand??spec.Sku?.Brand??p.Brand,SpecificationJson=spec.Snapshot,Description=line.Description,GroupName=line.GroupName,ParameterSnapshot=previous?.ParameterSnapshot??"[]",UnitPrice=0,DiscountPercent=0,TaxRate=0,OriginalNet=0,OriginalTax=0,OriginalGross=0,AllocatedDiscount=0,Net=0,Tax=0,Gross=0,PriceRevision=0,TierMinimum=1,PriceSource="manual"});
  }
  await DocumentContactService.Resolve(db,a,input.CustomerId,input.Contact,old?.BusinessContact??ContactSnapshot.Empty);
  await ContractService.CheckLedgerAmounts(db,a.CompanyId,input.Id,input.Amount);
  if(Rules.Violation(problems) is {} error)throw error;
  return(customer,lines);
 }
 internal static async Task<Guid> SaveRentalWithinAsync(IWorkspace db,Actor a,ContractDraft input,Guid key,Contract? old)
 {
  return await BusinessExecutor.Once(db,a,"contract.save",key,input,async()=>
  {
   var data=await ValidateRentalAsync(db,a,input,old);var party=await SigningPartyService.ResolveAsync(db,a,input,old);
   var contact=await DocumentContactService.Resolve(db,a,input.CustomerId,input.Contact,old?.BusinessContact??ContactSnapshot.Empty);
   await db.SaveRentalContractAsync(a,input,data.Customer,data.Lines,old);
   var saved=(await db.ContractAsync(a.CompanyId,input.Id))!;
   await db.SaveContractPartyAsync(a.CompanyId,saved.VersionId,party.Id,party.Profile);
   await db.SaveBusinessContactAsync("contract_versions",a.CompanyId,saved.VersionId,contact);
   await DocumentFlowService.InitializeWithinAsync(db,a,new("contract",input.Id));return input.Id;
  });
 }
 internal static async Task LockContractSourceAsync(IWorkspace db,Actor a,Contract c)
 {
  if(c.DirectArchive)throw new RuleViolation("历史合同保留原件，不办理拟稿合同的批准、签署或修订流程。");
  if(c.OrderId is Guid order)await db.LockOrderAsync(a.CompanyId,order);
 }
}
