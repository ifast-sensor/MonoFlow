using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record ServiceCompletionCommand(Guid OrderId,long Version,Guid Key,Guid LineId,decimal Quantity,DateOnly Date,string Note);
public sealed record ServiceReversalCommand(Guid OrderId,long Version,Guid Key,Guid CompletionId,string Reason);
public sealed class ServiceCompletion
{
 public Guid Id{get;set;}public Guid OrderId{get;set;}public Guid OrderItemId{get;set;}public decimal Quantity{get;set;}public DateOnly CompletedDate{get;set;}
 public string Note{get;set;}="";public string Actor{get;set;}="";public bool Reversed{get;set;}public string Reason{get;set;}="";
}
public partial interface IWorkspace
{
 Task<IReadOnlyList<ServiceCompletion>> ServiceCompletionsAsync(Guid company,Guid order);
 Task RecordServiceCompletionAsync(Actor actor,SalesDocument order,ServiceCompletionCommand command);
 Task ReverseServiceCompletionAsync(Actor actor,SalesDocument order,ServiceReversalCommand command);
}
public sealed class ServiceCompletionService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<IReadOnlyList<ServiceCompletion>> HistoryAsync(Guid order)=>run.Query(async(db,a)=>{await SalesService.Load(db,a,order,true);return await db.ServiceCompletionsAsync(a.CompanyId,order);});
 public Task<Guid> ConfirmAsync(ServiceCompletionCommand cmd)=>run.Write((db,a)=>ConfirmWithinAsync(db,a,cmd));
 public Task<Guid> ReverseAsync(ServiceReversalCommand cmd)=>run.Write((db,a)=>ReverseWithinAsync(db,a,cmd));
 internal static async Task<Guid> ConfirmWithinAsync(IWorkspace db,Actor a,ServiceCompletionCommand cmd)
 {
  await db.LockOrderAsync(a.CompanyId,cmd.OrderId);var o=await SalesService.Load(db,a,cmd.OrderId,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.service.complete");
  return await BusinessExecutor.Once(db,a,"order.service.complete",cmd.Key,cmd,async()=>{
   BusinessExecutor.Version(o.Version,cmd.Version);BusinessExecutor.State(o.Status,"confirmed");
   var l=o.Lines.SingleOrDefault(l=>l.Id==cmd.LineId&&l.Kind==ProductKinds.Service)??throw new RuleViolation("请选择订单中的服务明细。");
   var product=await db.ProductAsync(a.CompanyId,l.ProductId,false)??throw new RuleViolation("服务目录项不存在。");if(product.FulfillmentBlocked)throw new RuleViolation("该服务已停止履约。");
   if(!QuantityRules.Valid(cmd.Quantity,l.Unit)||cmd.Quantity>l.RemainingQuantity)throw new RuleViolation("完成数量无效或超过剩余服务数量。");
   if(cmd.Date<o.Date||cmd.Date>BusinessDate.Today)throw new RuleViolation("服务完成日期须在订单日期与今天之间。");
   Rules.Required(cmd.Note,"服务完成说明",1000);await db.RecordServiceCompletionAsync(a,o,cmd);await DocumentFlowService.SynchronizeOrderWithinAsync(db,a,o.Id);return o.Id;
  });
 }
 internal static async Task<Guid> ReverseWithinAsync(IWorkspace db,Actor a,ServiceReversalCommand cmd)
 {
  await db.LockOrderAsync(a.CompanyId,cmd.OrderId);var o=await SalesService.Load(db,a,cmd.OrderId,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.service.complete");
  return await BusinessExecutor.Once(db,a,"order.service.reverse",cmd.Key,cmd,async()=>{
   BusinessExecutor.Version(o.Version,cmd.Version);BusinessExecutor.State(o.Status,"confirmed");
   var record=(await db.ServiceCompletionsAsync(a.CompanyId,o.Id)).SingleOrDefault(c=>c.Id==cmd.CompletionId)??throw new RuleViolation("服务完成记录不存在。");
   if(record.Reversed)throw new RuleViolation("该服务完成记录已撤销。");Rules.Required(cmd.Reason,"撤销原因",1000);
   await db.ReverseServiceCompletionAsync(a,o,cmd);await DocumentFlowService.SynchronizeOrderWithinAsync(db,a,o.Id);return o.Id;
  });
 }
}
