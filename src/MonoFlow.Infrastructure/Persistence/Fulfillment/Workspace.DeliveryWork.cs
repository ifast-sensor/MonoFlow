using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<DeliveryWork>> DeliveryWorksAsync(Actor a,Guid order)=>Query<DeliveryWork>("SELECT w.*,u.name assignee FROM delivery_work_items w JOIN users u ON u.company_id=w.company_id AND u.id=w.assignee_id WHERE w.company_id=@CompanyId AND w.order_id=@order ORDER BY w.created_at DESC LIMIT 100",new{a.CompanyId,order});
 public async Task SaveDeliveryWorkAsync(Actor a,DeliveryWork w)
 {
  var args=new{a.CompanyId,w.Id,w.OrderId,w.Version,w.AssigneeId,w.Title,w.Note,w.DueDate,actor=a.Id};
  Guid? previousAssignee=null;
  if(w.Version==0){
   if(await One<long>("SELECT count(*) FROM delivery_work_items WHERE company_id=@CompanyId AND order_id=@OrderId",args)>=100)throw new RuleViolation("此订单交付事项已达 100 条。");
   await Execute("INSERT INTO delivery_work_items(id,company_id,order_id,assignee_id,title,note,due_date,created_by) VALUES(@Id,@CompanyId,@OrderId,@AssigneeId,@Title,@Note,@DueDate,@actor)",args);
  }else{
   previousAssignee=await One<Guid?>("SELECT assignee_id FROM delivery_work_items WHERE company_id=@CompanyId AND order_id=@OrderId AND id=@Id AND version=@Version AND state='open'",args);
   Changed(await Execute("UPDATE delivery_work_items SET assignee_id=@AssigneeId,title=@Title,note=@Note,due_date=@DueDate,version=version+1,updated_at=now() WHERE company_id=@CompanyId AND order_id=@OrderId AND id=@Id AND version=@Version AND state='open'",args));
  }
  if(previousAssignee!=w.AssigneeId){
   if(previousAssignee is Guid previous)await CancelWeixinNotificationsAsync(previous,$"notification/delivery/{w.Id:N}/");
   await QueueWeixinNotificationAsync(w.AssigneeId,new("delivery",w.Id,DocumentId:w.OrderId),w.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
  }
  await Audit(a,"deliverywork.save",w.OrderId,"交付待办已指派；不含商业价格");
 }
 public async Task FinishDeliveryWorkAsync(Actor a,Guid order,Guid id,long version,string note){Changed(await Execute("UPDATE delivery_work_items SET state='completed',completion_note=@note,version=version+1,updated_at=now() WHERE company_id=@CompanyId AND order_id=@order AND id=@id AND version=@version AND assignee_id=@actor AND state='open'",new{a.CompanyId,order,id,version,note,actor=a.Id}));await Audit(a,"deliverywork.complete",order,"交付事项已记录处理说明；未替代正式发货签收动作");}
}
