using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class ShipmentService
{
 public Task<Guid> ReleaseBeforeOrderAsync(ShipmentAdvanceRelease input)=>run.Write((db,a)=>ReleaseBeforeOrderWithinAsync(db,a,input));
 // 放行绑定保存后的版本；再编辑草稿会自然失效，不能扩大到其他单据。
 internal static async Task<Guid> ReleaseBeforeOrderWithinAsync(IWorkspace db,Actor a,ShipmentAdvanceRelease input)
 {
  await db.LockShipmentAsync(a.CompanyId,input.Id);var s=await Load(db,a,input.Id);RequireAccess(a,s,"shipment.release");
  return await BusinessExecutor.Once(db,a,"shipment.advance.release",input.Key,input,async()=>{
   BusinessExecutor.Version(s.Version,input.Version);BusinessExecutor.State(s.Status,"draft");
   if(s.SourceKind!="direct"||s.Purpose!="sale")throw new RuleViolation("先行放行只适用于无订单的直接销售待发货单。");
   await DocumentFlowService.EnsureEditableWithinAsync(db,a,new("shipment",s.Id));
   Rules.Required(input.Reason,"先行发货原因",1000);await db.ReleaseShipmentAdvanceAsync(a,s,input.Reason);return s.Id;
  });
 }
 public Task<Guid> LinkOrderAsync(ShipmentOrderLink input)=>run.Write((db,a)=>LinkOrderWithinAsync(db,a,input));
 // 复用订单来源字段和现有履约视图；原始来源及发货快照保留，不创建第二次发货。
 internal static async Task<Guid> LinkOrderWithinAsync(IWorkspace db,Actor a,ShipmentOrderLink input)
 {
  await LockSourceAsync(db,a.CompanyId,input.OrderId,null,input.Id);var s=await Load(db,a,input.Id);RequireAccess(a,s,"shipment.write");RequireAccess(a,s,"shipment.confirm");
  var order=await Order(db,a,input.OrderId);ResourceAuthorization.ForShipmentSource("order",order.Access).Require(a,"shipment.write");ResourceAuthorization.ForShipmentSource("order",order.Access).Require(a,"shipment.view");
  return await BusinessExecutor.Once(db,a,"shipment.order.link",input.Key,input,async()=>{
   BusinessExecutor.Version(s.Version,input.Version);BusinessExecutor.Version(order.Version,input.OrderVersion);BusinessExecutor.State(order.Status,"confirmed");BusinessExecutor.State(s.Status,"posted","received");
   if(s.SourceKind!="direct"||s.Purpose!="sale"||s.OrderId is not null||s.CustomerId!=order.CustomerId)throw new RuleViolation("仅可把未关联订单的直接销售发货关联到同一客户的订单。");
   Rules.Required(input.Reason,"关联说明",1000);
   if(input.Lines is null||input.Lines.Count!=s.Lines.Count||s.Lines.Any(l=>!input.Lines.ContainsKey(l.Id))||s.Lines.Sum(l=>l.Effective)<=0)throw new RuleViolation("请完整匹配本单的每条发货明细。");
   foreach(var group in s.Lines.GroupBy(l=>input.Lines[l.Id])){
    var target=order.Lines.SingleOrDefault(l=>l.Id==group.Key&&l.RequiresShipment)??throw new RuleViolation("请选择该订单的实物明细。");
    if(group.Any(l=>l.ProductId!=target.ProductId||l.SpecificationId!=LineSpecification.Read(target.SpecificationJson).SpecificationId||l.Unit!=target.Unit||!LineSpecification.Read(l.SpecificationJson).SameConfiguration(LineSpecification.Read(target.SpecificationJson))))throw new RuleViolation("关联明细的产品、SKU、交付规格和单位须一致。");
    if(group.Sum(l=>l.Effective)>target.RemainingQuantity)throw new RuleViolation("本批有效已发数量超过订单剩余数量。");
   }
   await db.LinkShipmentOrderAsync(a,s,order,input);await DocumentFlowService.SynchronizeOrderWithinAsync(db,a,order.Id);return s.Id;
  });
 }
}
