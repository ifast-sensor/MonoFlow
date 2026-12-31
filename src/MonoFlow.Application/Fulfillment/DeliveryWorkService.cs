using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class DeliveryWork
{
 public Guid Id{get;set;}=Guid.NewGuid();public Guid OrderId{get;set;}public long Version{get;set;}public Guid AssigneeId{get;set;}public string Title{get;set;}="";public string Note{get;set;}="";public DateOnly? DueDate{get;set;}public string State{get;set;}="open";public string CompletionNote{get;set;}="";public string Assignee{get;set;}="";public DateTime UpdatedAt{get;set;}
}
public partial interface IWorkspace
{
 Task<IReadOnlyList<DeliveryWork>> DeliveryWorksAsync(Actor a,Guid order);
 Task SaveDeliveryWorkAsync(Actor a,DeliveryWork input);
 Task FinishDeliveryWorkAsync(Actor a,Guid order,Guid id,long version,string note);
}
public sealed class DeliveryWorkService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<IReadOnlyList<DeliveryWork>> GetAsync(Guid order)=>run.Query(async(db,a)=>{await SalesService.Load(db,a,order,true,includeAmounts:false);return await db.DeliveryWorksAsync(a,order);});
 public Task<Guid> SaveAsync(DeliveryWork input,Guid key)=>run.Write((db,a)=>SaveWithinAsync(db,a,input,key));
 internal static async Task<Guid> SaveWithinAsync(IWorkspace db,Actor a,DeliveryWork input,Guid key){var order=await SalesService.Load(db,a,input.OrderId,true,includeAmounts:false);ResourceAuthorization.For("order",order.Access).Require(a,"deliverywork.assign");return await BusinessExecutor.Once(db,a,"deliverywork.save",key,input,async()=>{BusinessExecutor.State(order.Status,"confirmed");var title=Rules.Required(input.Title,"交付事项",160);Rules.Length(input.Note,2000);var assignee=await db.ActorAsync(input.AssigneeId);if(!CollaborationService.CanReceiveTask(assignee,order.Access,"order","delivery"))throw new RuleViolation("请选择已分配此订单且具有处理权限的交付成员。");input.Title=title;await db.SaveDeliveryWorkAsync(a,input);return input.Id;});}
 public Task<Guid> CompleteAsync(Guid orderId,Guid id,long version,Guid key,string note)=>run.Write((db,a)=>CompleteWithinAsync(db,a,orderId,id,version,key,note));
 internal static async Task<Guid> CompleteWithinAsync(IWorkspace db,Actor a,Guid orderId,Guid id,long version,Guid key,string note){var order=await SalesService.Load(db,a,orderId,true,includeAmounts:false);ResourceAuthorization.For("order",order.Access).Require(a,"deliverywork.complete");return await BusinessExecutor.Once(db,a,"deliverywork.complete",key,new{orderId,id,version,note},async()=>{BusinessExecutor.State(order.Status,"confirmed");var item=(await db.DeliveryWorksAsync(a,orderId)).SingleOrDefault(x=>x.Id==id)??throw new RuleViolation("交付待办不存在。");if(item.AssigneeId!=a.Id)throw new RuleViolation("只有当前指派人可以完成交付待办。");BusinessExecutor.Version(item.Version,version);BusinessExecutor.State(item.State,"open");await db.FinishDeliveryWorkAsync(a,orderId,id,version,Rules.Required(note,"处理说明",2000));return id;});}
}
