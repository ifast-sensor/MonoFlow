using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record OrderAdjustmentSyncShipment(Guid Id,string Number,long Version);
public sealed record OrderAdjustmentLineCapability(Guid LineId,bool DescriptionAllowed,string Customization,string SkuCorrection,bool BasisRequired,bool RequiresUserConfirmation,bool SkuCorrectionRequiresUserConfirmation,IReadOnlyList<OrderAdjustmentSyncShipment> SyncDraftShipments);

public partial interface IWorkspace
{
 Task<IReadOnlyList<Guid>> OrderAdjustmentProtectedLineIdsAsync(Guid company,Guid order,Guid[] lineIds);
 Task SaveOrderAdjustmentAsync(Actor actor,SalesDocument before,OrderDraft input,ContactSnapshot contact,IReadOnlyList<SalesLine> lines,IReadOnlyList<OrderAdjustmentShipment> shipments);
 Task<IReadOnlyList<Guid>> OrderAdjustmentShipmentIdsAsync(Guid company,Guid order,Guid[] lineIds);
 Task<IReadOnlyList<OrderAdjustmentContract>> OrderAdjustmentContractsAsync(Guid company,Guid order,Guid[] lineIds);
}
// 页面与小易共用调整校验；保留成交快照，并在保存事务内同步受影响的发货草稿。
public sealed partial class SalesService
{
 internal const string OrderAdjustmentRestriction="已确认订单仅可调整资料、定制属性及纠正未履约明细的 SKU；数量、价格、税率及成交条款不可直接修改。";
 public static OrderDraft AdjustmentDraft(SalesDocument order)=>(OrderDraft)Draft(order,"order");
 public Task<CommercialUpdatePreview> PreviewOrderAdjustmentAsync(OrderDraft input)=>Read(async(db,a)=>{input.AdjustmentContextHash=null;var order=await Load(db,a,input.Id,true);ResourceAuthorization.For("order",order.Access).Require(a,"order.write","order.amount.read");var preview=await PreviewConfirmedOrder(db,a,order,input);input.AdjustmentContextHash=preview.AdjustmentContextHash;return preview;});
 internal static async Task<List<SalesLine>> ValidateOrderAdjustment(IWorkspace db,Actor a,SalesDocument old,OrderDraft input)
 {
  Version(old,input.Version);State(old,"confirmed");Rules.Required(input.AdjustmentReason,"变更原因",1000);
  Rules.Length(input.Title,120,label:"标题");if(input.Title.Any(char.IsControl))throw new RuleViolation("标题不能包含换行或控制字符。");
  if(input.Lines.Count!=old.Lines.Count||input.Lines.Select(l=>l.Id).Distinct().Count()!=old.Lines.Count||input.Lines.Any(l=>old.Lines.All(o=>o.Id!=l.Id)))throw new RuleViolation("已确认订单不能新增、移除或替换明细行。");
  // Compare the complete input after restoring only the explicitly editable fields. This keeps new
  // commercial fields locked by default; only an explicit SKU correction refreshes the selected product snapshot.
  var baseline=AdjustmentDraft(old);var normalized=JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(input))!;
  normalized.Title=baseline.Title;normalized.Contact=baseline.Contact;normalized.AdjustmentReason=null;normalized.AdjustmentBasis=null;normalized.AdjustmentContextHash=null;
  foreach(var line in normalized.Lines)
  {
   var original=baseline.Lines.Single(l=>l.Id==line.Id);
   line.ProductId=original.ProductId;line.SpecificationId=original.SpecificationId;line.SpecificationVersion=original.SpecificationVersion;
   line.Description=original.Description;line.GroupName=original.GroupName;line.CustomSpecifications=original.CustomSpecifications;
  }
  normalized.Lines=baseline.Lines.Select(l=>normalized.Lines.Single(x=>x.Id==l.Id)).ToList();
  if(JsonSerializer.Serialize(normalized)!=JsonSerializer.Serialize(baseline))throw new RuleViolation(OrderAdjustmentRestriction,"order_adjustment_restricted");
  var correctionIds=input.Lines.Where(l=>SkuChanged(old.Lines.Single(o=>o.Id==l.Id),l)).Select(l=>l.Id).ToArray();
  if(correctionIds.Length>0 && (await db.OrderAdjustmentProtectedLineIdsAsync(a.CompanyId,old.Id,correctionIds)).FirstOrDefault() is var protectedId && protectedId!=Guid.Empty)
   throw AdjustmentBlocked(protectedId,"此明细有关联的非草稿发货或服务履约记录，不能覆盖原 SKU；未发货的已取消发货单可先单独清理。","historical_fulfillment");
  var lines=new List<SalesLine>();
  foreach(var line in input.Lines)
  {
   Rules.Length(line.Description,2000,label:"明细说明");Rules.Length(line.GroupName,80,label:"分组");
   var original=old.Lines.Single(l=>l.Id==line.Id);var copy=JsonSerializer.Deserialize<SalesLine>(JsonSerializer.Serialize(original))!;
   copy.Position=lines.Count+1;copy.Description=line.Description;copy.GroupName=line.GroupName;
   if(SkuChanged(original,line))
   {
    if(original.FulfilledQuantity>0||original.TerminatedQuantity>0)throw AdjustmentBlocked(original.Id,"此明细已有履约或终止量，不能纠正 SKU。","fulfilled_or_terminated");
    a.Require("product.view");
    var product=await db.ProductAsync(a.CompanyId,line.ProductId,false)??throw new RuleViolation("型号不存在。");
    if(!product.Active||product.FulfillmentBlocked)throw new RuleViolation("目标型号已停用或暂停履约。");
    if(product.Kind!=original.Kind||product.Unit!=original.Unit)throw new RuleViolation("规格纠正须保持原明细的实物/服务类型及计量单位。");
    var sku=(await db.ProductSpecificationsAsync(a.CompanyId,product.Id,false)).SingleOrDefault(x=>x.Id==line.SpecificationId&&x.Active)??throw new RuleViolation("请选择目标型号下的启用 SKU。");
    if(line.SpecificationVersion is not long version)throw new RuleViolation("请重新选择目标 SKU 以核对版本。","version_conflict");
    BusinessExecutor.Version(sku.Version,version);
    copy.SpecificationJson=JsonSerializer.Serialize(LineSpecification.FromSku(sku).WithCustomization(line.CustomSpecifications));
    copy.Brand=sku.Brand is {Length:>0} skuBrand?skuBrand:product.Brand;
    if(product.Id!=original.ProductId)
    {
     copy.ProductId=product.Id;copy.ProductCode=product.Code;copy.ProductName=product.Name;copy.Manufacturer="";
     var definitions=await db.ParameterDefinitionsAsync(a.CompanyId,product.CategoryId);var values=await db.ParameterValuesAsync(a.CompanyId,product.Id);
     ProductParameters.Validate(definitions.Where(d=>d.Active).ToArray(),values);
     copy.ParameterSnapshot=SerializeParameterSnapshot(definitions,values);
    }
   }
   else if(JsonSerializer.Serialize(line.CustomSpecifications)!=JsonSerializer.Serialize(QuoteLineInput.From(original).CustomSpecifications))
   {
    if(original.FulfilledQuantity>0||original.TerminatedQuantity>0)
     throw AdjustmentBlocked(original.Id,"此明细已有履约或终止量，不能改写交付规格；可补充说明，或按实际业务办理更正。","fulfilled_or_terminated");
    var specification=LineSpecification.Read(original.SpecificationJson);
    if(line.CustomSpecifications is null&&specification.SpecificationId is null)throw new RuleViolation("没有基础 SKU 的定制明细须保留至少一项定制属性。");
    copy.SpecificationJson=JsonSerializer.Serialize(specification.WithCustomization(line.CustomSpecifications));
   }
   lines.Add(copy);
  }
  var contact=await DocumentContactService.Resolve(db,a,old.CustomerId,input.Contact,old.BusinessContact);
  if(contact==old.BusinessContact&&input.Title==old.Title&&JsonSerializer.Serialize(lines)==JsonSerializer.Serialize(old.Lines))throw new RuleViolation("没有需要保存的订单资料修改。");
  return lines;
 }
 internal static bool SkuChanged(SalesLine before,QuoteLineInput after){var old=LineSpecification.Read(before.SpecificationJson);return before.ProductId!=after.ProductId||old.SpecificationId!=after.SpecificationId||old.Version!=after.SpecificationVersion;}
 internal static bool HasSkuCorrections(CommercialUpdatePreview preview)=>preview.After.Lines.Any(l=>SkuChanged(preview.Before.Lines.Single(b=>b.Id==l.Id),QuoteLineInput.From(l)));
 internal static async Task<CommercialUpdatePreview> PreviewConfirmedOrder(IWorkspace db,Actor a,SalesDocument old,OrderDraft input)
 {
  var lines=await ValidateOrderAdjustment(db,a,old,input);
  var impact=await OrderAdjustmentImpact(db,a,old,input,lines);
  var contact=await DocumentContactService.Resolve(db,a,old.CustomerId,input.Contact,old.BusinessContact);
  CommercialUpdateValues Values(List<SalesLine> rows,string title,ContactSnapshot value)=>new(null,old.Terms??"",old.DiscountReason??"",old.NegotiatedGross,new(old.OriginalGross!.Value,old.Net!.Value,old.Tax!.Value,old.Gross!.Value),old.NeedsReview,old.ReviewedBy is not null,rows,title){Contact=value,PriceBasis=old.PriceBasis==PricingCalculator.Exclusive?null:old.PriceBasis};
  return new("order",old.Id,old.Number,old.Version,old.Revision,old.VersionId,old.CustomerId,old.CustomerCode,old.CustomerName,0,old.OwnerId,old.OwnerName,a.Id,a.Name,old.Date,old.Currency,old.Recipient,old.Phone,old.ShippingAddress,old.CustomerPo,old.DeliveryInstructions,Values(old.Lines,old.Title,old.BusinessContact),Values(lines,input.Title,contact)){AdjustmentReason=input.AdjustmentReason,AdjustmentBasis=input.AdjustmentBasis,AdjustmentContextHash=impact.Hash,RelatedShipments=impact.Shipments.Count>0?impact.Shipments:null,RelatedContracts=impact.Contracts.Count>0?impact.Contracts:null};
 }
 internal sealed record AdjustmentImpact(IReadOnlyList<OrderAdjustmentShipment> Shipments,IReadOnlyList<OrderAdjustmentContract> Contracts,string? Hash);
 static RuleViolation AdjustmentBlocked(Guid lineId,string message,string reason)
 {
  var error=new RuleViolation(message,"order_customization_blocked");error.Data["businessContext"]=new{lineId,reason,refreshTool="get_order",allowedAlternative="lineChanges[].description"};return error;
 }
 // Read the same affected rows for preview and commit; the hash also binds additions/removals of linked drafts.
 internal static async Task<AdjustmentImpact> OrderAdjustmentImpact(IWorkspace db,Actor a,SalesDocument old,OrderDraft input,IReadOnlyList<SalesLine> lines,bool saving=false)
 {
  var changed=lines.Where(l=>l.ProductId!=old.Lines.Single(o=>o.Id==l.Id).ProductId||l.SpecificationJson!=old.Lines.Single(o=>o.Id==l.Id).SpecificationJson).ToDictionary(l=>l.Id);
  if(changed.Count==0)return new([],[],null);
  var ids=changed.Keys.Order().ToArray();var shipments=new List<OrderAdjustmentShipment>();
  foreach(var id in (await db.OrderAdjustmentShipmentIdsAsync(a.CompanyId,old.Id,ids)).Order())
  {
   if(saving)await db.LockShipmentAsync(a.CompanyId,id);
   var shipment=await ShipmentService.Load(db,a,id);ShipmentService.RequireAccess(a,shipment,"shipment.write");
   BusinessExecutor.State(shipment.Status,"draft");
   var rows=shipment.Lines.Where(l=>l.OrderItemId is {} item&&changed.ContainsKey(item))
    .Select(l=>new OrderAdjustmentShipmentLine(l.Id,l.OrderItemId!.Value,l.SpecificationJson,changed[l.OrderItemId.Value].SpecificationJson)).OrderBy(l=>l.Id).ToArray();
   shipments.Add(new(shipment.Id,shipment.Number,shipment.Version,rows));
  }
  var contracts=await db.OrderAdjustmentContractsAsync(a.CompanyId,old.Id,ids);
  foreach(var id in contracts.Select(c=>c.Id).Distinct())await ContractService.Load(db,a,id,includeAmounts:false);
  foreach(var item in changed.Values.Where(l=>contracts.Any(c=>c.OrderItemId==l.Id)))
  {
   var previous=LineSpecification.Read(old.Lines.Single(l=>l.Id==item.Id).SpecificationJson);
   var next=LineSpecification.Read(item.SpecificationJson);
   if(!PreservesSpecificationValues(previous,next)||contracts.Where(c=>c.OrderItemId==item.Id).Any(c=>!PreservesSpecificationValues(LineSpecification.Read(c.SpecificationJson),next)))
    throw AdjustmentBlocked(item.Id,"规格变更与订单或合同已有规格不一致，须先处理业务变更，不能作为纠正或补录直接保存。","contract_specification_conflict");
   if(string.IsNullOrWhiteSpace(input.AdjustmentBasis))throw AdjustmentBlocked(item.Id,"此明细关联合同；规格纠正或补录须填写原约定的来源和依据，并在确认卡核对，不改写合同原件。","supplement_basis_required");
  }
  Rules.Length(input.AdjustmentBasis,2000,label:"原约定依据");
  var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{shipments,contracts,corrections=lines.Where(l=>SkuChanged(old.Lines.Single(o=>o.Id==l.Id),QuoteLineInput.From(l))).ToArray()}))));
  if(input.AdjustmentContextHash is {} expected&&expected!=hash||saving&&input.AdjustmentContextHash is null&&(shipments.Count>0||contracts.Count>0||lines.Any(l=>SkuChanged(old.Lines.Single(o=>o.Id==l.Id),QuoteLineInput.From(l)))))
   throw new RuleViolation("关联单据已变化或尚未核对，请重新预览订单及待发货单的调整。","order_adjustment_context_changed");
  return new(shipments,contracts,hash);
 }
 internal static bool PreservesSpecificationValues(LineSpecification before,LineSpecification after)=>before.Values.All(v=>after.Values.Any(n=>string.Equals(v.Name,n.Name,StringComparison.OrdinalIgnoreCase)&&v.Number==n.Number&&v.Text==n.Text&&v.Unit==n.Unit));

 internal static async Task<OrderAdjustmentLineCapability[]> OrderAdjustmentCapabilities(IWorkspace db,Actor executor,IReadOnlyList<Actor> audience,SalesDocument order,bool requireAudienceReferences=true)
 {
  var allowed=order.Status=="confirmed"&&ResourceAuthorization.For("order",order.Access).Can(executor,"order.write","order.amount.read")
   &&(!requireAudienceReferences||audience.All(v=>v.Has("customer.view")&&v.Has("product.view")))
   &&ResourceAuthorization.For("order",order.Access).CanAll(audience,"order.amount.read");
  var result=new List<OrderAdjustmentLineCapability>();var shipments=new List<Shipment>();IReadOnlyList<OrderAdjustmentContract> contracts=[];var visibleContracts=new Dictionary<Guid,bool>();
  if(allowed){var ids=order.Lines.Where(l=>l.FulfilledQuantity==0&&l.TerminatedQuantity==0).Select(l=>l.Id).ToArray();
   if(ids.Length>0){foreach(var id in await db.OrderAdjustmentShipmentIdsAsync(executor.CompanyId,order.Id,ids))shipments.Add((await db.ShipmentAsync(executor.CompanyId,id))!);
    contracts=await db.OrderAdjustmentContractsAsync(executor.CompanyId,order.Id,ids);
    foreach(var id in contracts.Select(c=>c.Id).Distinct()){var contract=(await db.ContractAsync(executor.CompanyId,id,amounts:false))!;visibleContracts[id]=ResourceAuthorization.For(contract).CanAll(audience);}
   }
  }
  var protectedLines=allowed?(await db.OrderAdjustmentProtectedLineIdsAsync(executor.CompanyId,order.Id,order.Lines.Select(l=>l.Id).ToArray())).ToHashSet():[];
  foreach(var line in order.Lines)
  {
   var status=!allowed?"unavailable":line.FulfilledQuantity>0||line.TerminatedQuantity>0?"fulfilled_or_terminated":"editable";
   var related=new List<OrderAdjustmentSyncShipment>();var basis=false;
   if(status=="editable")
   {
    foreach(var shipment in shipments.Where(s=>s.Lines.Any(l=>l.OrderItemId==line.Id)))
    {
     var authorization=ResourceAuthorization.For(shipment);
     if(!authorization.Can(executor,"shipment.write")||!authorization.CanAll(audience)){status="related_access_required";break;}
     related.Add(new(shipment.Id,shipment.Number,shipment.Version));
    }
    var linked=contracts.Where(c=>c.OrderItemId==line.Id).ToArray();basis=linked.Length>0;
    if(linked.Any(c=>!visibleContracts[c.Id]))status="related_access_required";
    if(status=="editable"&&basis)status="supplement_only";
   }
   result.Add(new(line.Id,allowed,status,protectedLines.Contains(line.Id)?"historical_fulfillment":status=="supplement_only"?"basis_required":status,basis&&status=="supplement_only",status=="supplement_only",true,status is "editable" or "supplement_only"?related:[]));
  }
  return result.ToArray();
 }
 public Task<IReadOnlyList<OrderAdjustmentLineCapability>> AdjustmentCapabilitiesAsync(Guid id)=>Read<IReadOnlyList<OrderAdjustmentLineCapability>>(async(db,a)=>
 {
  var order=await Load(db,a,id,true);
  return await OrderAdjustmentCapabilities(db,a,[a],order,requireAudienceReferences:false);
 });

}
