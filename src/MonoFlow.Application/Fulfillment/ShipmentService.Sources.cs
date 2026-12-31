using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class ShipmentService
{
 // 三种来源只负责提供权限、快照和数量上限，后续共用发货流程。
 private sealed record Source(Shipment Shipment,SalesDocument? Order=null,Loan? Loan=null,Dictionary<Guid,SalesDocument>? Orders=null)
 {public long Version=>Order?.Version??Loan?.Version??0;}
 internal static void RequireAccess(Actor a,Shipment s,string permission="shipment.view")
 =>ResourceAuthorization.For(s).Require(a,permission);
 // 所有写入按来源、发货单的顺序加锁，避免分批确认突破累计数量。
 internal static async Task LockSourceAsync(IWorkspace db,Guid company,Guid? order,Guid? loan,Guid? shipment=null)
 {
  if(order is Guid o)await db.LockOrderAsync(company,o);
  if(loan is Guid l)await db.LockLoanAsync(company,l);
  if(shipment is Guid s)await db.LockShipmentAsync(company,s);
 }
 internal static async Task LockShipmentSourcesAsync(IWorkspace db,Guid company,Shipment? shipment,ShipmentDraft? draft=null)
 {
  var ids=(shipment?.OrderIds()??[]).Concat(draft?.OrderIds()??[]);
  foreach(var id in ids.Distinct().Order())await db.LockOrderAsync(company,id);
  await LockSourceAsync(db,company,null,shipment?.LoanId??draft?.LoanId,shipment?.Id);
 }
 private static async Task<Source> ResolveSourceAsync(IWorkspace db,Actor a,ShipmentDraft d,Shipment? old=null,string? permission="shipment.write")
 {
  if(d.SourceKind is not ("order" or "loan" or "direct")||
     (d.SourceKind=="order")!=(d.OrderId is not null)||(d.SourceKind=="loan")!=(d.LoanId is not null))throw new RuleViolation("请选择一种有效的发货来源。");
  if(old is not null&&(old.SourceKind!=d.SourceKind||old.OrderId!=d.OrderId||old.LoanId!=d.LoanId||d.CustomerId!=Guid.Empty&&d.CustomerId!=old.CustomerId))throw new RuleViolation("已有发货单不能更换来源或客户。");
  var s=new Shipment{Id=d.Id,CompanyId=a.CompanyId,SourceKind=d.SourceKind,OrderId=d.OrderId,LoanId=d.LoanId,Purpose=d.Purpose};
  Source source;
  if(d.OrderId is Guid orderId)
  {
   var order=await Order(db,a,orderId);BusinessExecutor.State(order.Status,"confirmed");
   s.CustomerId=order.CustomerId;s.CustomerName=order.CustomerName;s.OrderNumber=order.Number;s.OwnerId=order.OwnerId;s.BusinessUsers=order.BusinessUsers;s.DeliveryUsers=order.DeliveryUsers;s.Purpose="sale";
   var orders=new Dictionary<Guid,SalesDocument>{{orderId,order}};
   foreach(var otherId in d.OrderIds().Where(id=>id!=orderId)){
    var other=await Order(db,a,otherId);BusinessExecutor.State(other.Status,"confirmed");
    if(other.CustomerId!=order.CustomerId)throw new RuleViolation("合并发货的订单必须属于同一客户。");
    orders.Add(other.Id,other);
   }
   if(orders.Count>1){
    s.AdditionalOrderAccess=orders.Values.Where(o=>o.Id!=orderId).Select(o=>o.Access).ToArray();
    s.OrderNumber=string.Join("、",orders.Values.Select(o=>o.Number));
    if(!d.Lines!.Any(l=>(l.OrderId??orderId)==orderId))throw new RuleViolation("请至少选择一行首张来源订单的明细。");
   }
   source=new(s,order,Orders:orders);
  }
  else if(d.LoanId is Guid loanId)
  {
   var loan=await LoanService.Load(db,a,loanId);BusinessExecutor.State(loan.Status,LoanStatuses.Open);
   s.CustomerId=loan.CustomerId;s.CustomerName=loan.CustomerName;s.LoanNumber=loan.Number;s.OwnerId=loan.HandlerId;s.DeliveryUsers=new HashSet<Guid>{loan.HandlerId};s.Purpose="loan";
   source=new(s,Loan:loan);
  }
  else
  {
   var customer=await CustomerActivityService.ReadCustomerWithinAsync(db,a,d.CustomerId);
   if(!customer.Active)throw new RuleViolation("客户已停用。");
   if(!ShipmentPurposes.Contains(d.Purpose)||d.Purpose=="loan")throw new RuleViolation("请选择发货用途；借用请关联租借记录。");
   s.CustomerId=customer.Id;s.CustomerName=old?.CustomerName??customer.Name;s.OwnerId=old?.OwnerId??(d.OwnerId==Guid.Empty?a.Id:d.OwnerId);s.DeliveryUsers=new HashSet<Guid>{s.OwnerId};
   if(old is not null&&d.OwnerId!=Guid.Empty&&d.OwnerId!=old.OwnerId)throw new RuleViolation("已有发货单不能更换负责人。");
   if((await db.PeopleAsync(a.CompanyId,[s.OwnerId])).SingleOrDefault() is not {Active:true})throw new RuleViolation("负责人须为本公司启用账号。");
   source=new(s);
  }
  if(d.CustomerId!=Guid.Empty&&d.CustomerId!=s.CustomerId)throw new RuleViolation("客户与发货来源不一致。");
  RequireAccess(a,s);if(permission is not null)RequireAccess(a,s,permission);return source;
 }
 private static async Task ResolveLinesAsync(IWorkspace db,Actor a,ShipmentDraft d,Source source,Shipment? old=null)
 {
  if(d.Lines is null||d.Lines.Count is <1 or >100)throw new RuleViolation("请填写 1～100 行发货明细；旧提案请重新准备。");
  var used=new HashSet<Guid>();var ids=new HashSet<Guid>();var serials=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
  var shipped=source.Loan is null?new Dictionary<Guid,decimal>():await db.LoanShippedQuantitiesAsync(a.CompanyId,source.Loan.Id);
  var position=0;
  foreach(var input in d.Lines)
  {
   if(input.Id==Guid.Empty||!ids.Add(input.Id))throw new RuleViolation("发货明细标识无效或重复。");
   if(input.Quantity<=0||input.Quantity!=decimal.Truncate(input.Quantity)||input.Quantity>999999999999m)throw new RuleViolation("本次数量须为正整数。");
   if(d.SourceKind!="order"&&input.OrderId.HasValue)throw new RuleViolation("非订单来源不能指定明细来源订单。");
   if(d.SourceKind!="direct"&&input.CustomSpecifications is not null)throw new RuleViolation("订单或租借发货沿用来源规格，不能在发货单重新定制。");
   var line=new ShipmentLine{Id=input.Id,Position=++position,Quantity=input.Quantity,OrderItemId=input.OrderItemId,LoanItemId=input.LoanItemId};
   if(source.Order is {} origin){line.OrderId=input.OrderId??origin.Id;line.OrderNumber=source.Orders![line.OrderId.Value].Number;}
   if(source.Order is {} primary && (input.OrderItemId.HasValue||input.SpecificationId is null))
   {
    var order=source.Orders![input.OrderId??primary.Id];
    var item=order.Lines.SingleOrDefault(x=>x.Id==input.OrderItemId&&x.RequiresShipment);
    if(item is null){
     // 回执带上来源订单实际可用的实物行，模型据此判断明细能否挂在该订单上，不必再试探。
     var shippable=order.Lines.Where(x=>x.RequiresShipment).ToArray();
     var error=new RuleViolation("发货明细行须对应来源订单的实物明细行；订单外 SKU 请按随货附加行填写产品和 SKU，并说明原因。");
     error.Data["businessContext"]=new{orderId=order.Id,orderNumber=order.Number,linePosition=position,submittedOrderItemId=input.OrderItemId,shippableLineCount=shippable.Length,shippableLines=shippable.Select(x=>new{id=x.Id,productCode=x.ProductCode,productName=x.ProductName,remainingQuantity=x.RemainingQuantity}).ToArray()};
     throw error;
    }
    if(input.LoanItemId is not null||!used.Add(item.Id))throw new RuleViolation("订单来源行不能重复或混用租借行。");
    line.ProductId=item.ProductId;line.SpecificationId=LineSpecification.Read(item.SpecificationJson).SpecificationId;line.ProductCode=item.ProductCode;line.ProductName=item.ProductName;line.Unit=item.Unit;line.Brand=item.Brand;line.Manufacturer=item.Manufacturer;line.GroupName=item.GroupName;line.SpecificationJson=item.SpecificationJson;line.ParameterSnapshot=item.ParameterSnapshot;
   }
   else if(source.Loan is {} loan)
   {
    var item=loan.Lines.SingleOrDefault(x=>x.Id==input.LoanItemId)??throw new RuleViolation("请选择来源租借记录的明细行。");
    var saved=old?.Lines.SingleOrDefault(l=>l.Id==input.Id&&l.LoanItemId==item.Id&&l.ProductId==item.ProductId);
    if(input.OrderItemId is not null||input.SpecificationId is not null&&input.SpecificationId!=saved?.SpecificationId||!used.Add(item.Id)||input.Quantity>item.Quantity-shipped.GetValueOrDefault(item.Id))throw new RuleViolation("租借发货数量不能超过尚未登记发货的借出数量，明细行不能重复。");
    line.ProductId=item.ProductId;line.ProductCode=item.ProductCode;line.ProductName=item.ProductName;line.Unit=item.Unit;
    if(saved is not null){line.SpecificationId=saved.SpecificationId;line.SpecificationJson=saved.SpecificationJson;line.Brand=saved.Brand;line.Manufacturer=saved.Manufacturer;line.ParameterSnapshot=saved.ParameterSnapshot;}
    if(item.Serials.Count>0&&(input.Serials??[]).Any(x=>!string.IsNullOrWhiteSpace(x)&&!item.Serials.Any(s=>string.Equals(s.Serial,x.Trim(),StringComparison.OrdinalIgnoreCase))))throw new RuleViolation("发货序列号须来自对应租借明细。");
   }
   else
   {
    if(line.OrderId is null||old?.Lines.Any(l=>l.Id==input.Id&&l.ProductId==input.ProductId&&l.SpecificationId==input.SpecificationId&&l.OrderItemId is null)!=true)a.Require("product.view");
    if(input.OrderItemId is not null||input.LoanItemId is not null||input.SpecificationId is not Guid skuId)throw new RuleViolation("请选择实物 SKU。");
    var product=await db.ProductAsync(a.CompanyId,input.ProductId,false)??throw new RuleViolation("产品不存在。");
    var sku=(await db.ProductSpecificationsAsync(a.CompanyId,product.Id,false)).SingleOrDefault(x=>x.Id==skuId&&x.Active)??throw new RuleViolation("SKU 已停用、删除或不属于所选产品。");
    if(!product.Active||product.Kind!=ProductKinds.Goods||product.FulfillmentBlocked)throw new RuleViolation("请选择启用且允许履约的实物产品。");
    var saved=old?.Lines.SingleOrDefault(x=>x.Id==input.Id&&x.ProductId==product.Id&&x.SpecificationId==skuId);
    line.ProductId=product.Id;line.SpecificationId=skuId;line.ProductCode=saved?.ProductCode??product.Code;line.ProductName=saved?.ProductName??product.Name;line.Unit=saved?.Unit??product.Unit;line.Brand=saved?.Brand??(sku.Brand is {Length:>0} skuBrand?skuBrand:product.Brand);
    var specification=(saved is null?LineSpecification.FromSku(sku):LineSpecification.Read(saved.SpecificationJson)).WithCustomization(input.CustomSpecifications);
    if(line.OrderId is Guid originId && source.Orders![originId].Lines.Any(x=>x.RequiresShipment&&x.ProductId==product.Id&&LineSpecification.Read(x.SpecificationJson).SameConfiguration(specification)))throw new RuleViolation("该 SKU 已列入来源订单，请选择订单行并填写本次数量。");
    if(source.Shipment.Lines.Any(x=>x.OrderId==line.OrderId&&x.ProductId==product.Id&&LineSpecification.Read(x.SpecificationJson).SameConfiguration(specification)))throw new RuleViolation("相同 SKU 和交付规格请合并数量；不同定制项可分行。");
    line.SpecificationJson=JsonSerializer.Serialize(specification);
    var definitions=await db.ParameterDefinitionsAsync(a.CompanyId,product.CategoryId);var values=await db.ParameterValuesAsync(a.CompanyId,product.Id);
    line.ParameterSnapshot=saved?.ParameterSnapshot??JsonSerializer.Serialize(definitions.Where(x=>x.Active).Select(x=>new{x.Id,x.Label,x.Unit,x.Kind,x.Required,Value=values.SingleOrDefault(v=>v.DefinitionId==x.Id)}));
   }
   if(input.ProductId!=Guid.Empty&&input.ProductId!=line.ProductId||input.SpecificationId is not null&&input.SpecificationId!=line.SpecificationId)throw new RuleViolation("产品或 SKU 与来源明细不一致。");
   var prior=old?.Lines.SingleOrDefault(x=>x.Id==line.Id);
   if(prior is not null&&(prior.OrderId!=line.OrderId||prior.OrderItemId!=line.OrderItemId||prior.LoanItemId!=line.LoanItemId||prior.ProductId!=line.ProductId||prior.SpecificationId!=line.SpecificationId))throw new RuleViolation("已有发货行不能更换产品或来源，请移除原行后新增。");
   foreach(var raw in input.Serials??[])
   {
    var value=(raw??"").Trim();if(value.Length==0)continue;
    if(value.Length>80||!serials.Add(value))throw new RuleViolation("序列号不能重复且最多 80 个字符。");
    line.Serials.Add(new(){ShipmentItemId=line.Id,Position=line.Serials.Count+1,Serial=value});
   }
   if(line.Serials.Count>line.Quantity)throw new RuleViolation("序列号数量不能超过本批数量。");
   source.Shipment.Lines.Add(line);
  }
  if(source.Orders is not null && OverageLines(source.Shipment,source.Orders).Count>0)Rules.Required(d.OverageReason,"超过订单剩余量或随货附加行的说明",1000);
 }
 public Task<Dictionary<Guid,decimal>> LoanProgressAsync(Guid id)=>run.Query(async(db,a)=>{await LoanService.Load(db,a,id);return await db.LoanShippedQuantitiesAsync(a.CompanyId,id);});
}
