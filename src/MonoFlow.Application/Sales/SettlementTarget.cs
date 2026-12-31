using MonoFlow.Domain;
namespace MonoFlow.Application;

public partial interface IWorkspace
{
 Task<OrderSettlement?> OrderSettlementAsync(Guid company,Guid order);
 Task TransferOrderSettlementAsync(Actor actor,Contract contract,Guid order);
}

public sealed partial class SalesService
{
 public Task<OrderSettlement?> SettlementAsync(Guid id)=>Read(async(db,a)=>{
  var order=await Load(db,a,id,true,includeAmounts:false);
  if(a.IsCustomer||!ResourceAuthorization.For("order",order.Access).Can(a,"order.amount.read"))return null;
  var summary=await db.OrderSettlementAsync(a.CompanyId,id);
  if(summary?.ContractId is Guid contract){
   var linked=await db.ContractAsync(a.CompanyId,contract,amounts:false);
   if(linked is null||!ResourceAuthorization.For(linked).Can(a,"contract.amount.read"))return null;
  }
  return summary;
 });
}

// Resolve the owner server-side for every preview and save. Never redirect a stale order proposal to a contract.
public sealed record SettlementTarget(Guid CompanyId,Guid Id,long Version,string Number,string Title,string CustomerName,
 ResourceAuthorization Access,OrderSettlement? Order=null)
{
 public string Kind=>Access.Kind;
 public bool IsOrder=>Kind=="order";
 public static SettlementTarget From(Contract c)=>new(c.CompanyId,c.Id,c.Version,c.Number,c.Title,c.CustomerName,ResourceAuthorization.For(c));
 public static async Task<SettlementTarget> Load(IWorkspace db,Actor actor,Guid contractId,Guid? orderId,bool writing=false)
 {
  if(actor.IsCustomer)throw new RuleViolation("客户账号不能操作结算记录。");
  if(orderId is not Guid id)return From(await ContractService.Load(db,actor,contractId,includeAmounts:false));
  if(contractId!=Guid.Empty||id==Guid.Empty)throw new RuleViolation("只可指定一张结算单据。");
  if(writing)await db.LockOrderAsync(actor.CompanyId,id);
  var order=await SalesService.Load(db,actor,id,true,includeAmounts:false);
  var access=ResourceAuthorization.For("order",order.Access);
  access.Require(actor,"order.amount.read");
  var summary=await db.OrderSettlementAsync(actor.CompanyId,id)??throw new RuleViolation("仅已确认或已关闭的订单可登记结算。");
  if(summary.ContractId.HasValue)throw new RuleViolation("订单已按合同结算，请刷新后从生效合同核对。");
  return new(order.CompanyId,id,order.Version,order.Number,order.Title,order.CustomerName,access,summary);
 }
 public bool Owns(DocumentAttachment file)=>IsOrder?file.OrderId==Id:file.ContractId==Id;
 public static string[] Permissions(string operation,string ledger)
 {
  var action=operation switch{"record" or "opening"=>"write","reverse"=>"reverse",_=>throw new RuleViolation("订单结算操作无效。")};
  return ["order.view","order.amount.read",$"order.{ledger}.{action}"];
 }
}
