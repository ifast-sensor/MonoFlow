using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<ServiceCompletion>> ServiceCompletionsAsync(Guid company,Guid order)=>Query<ServiceCompletion>("SELECT c.id,c.order_id,c.order_item_id,c.quantity,c.completed_date,c.note,u.name AS actor,r.id IS NOT NULL AS reversed,coalesce(r.reason,'') AS reason FROM service_completions c JOIN users u ON u.company_id=c.company_id AND u.id=c.created_by LEFT JOIN service_completion_reversals r ON r.company_id=c.company_id AND r.completion_id=c.id WHERE c.company_id=@company AND c.order_id=@order ORDER BY c.created_at DESC,c.id",new{company,order});
 async Task BumpServiceOrder(Actor a,SalesDocument o)=>Changed(await Execute("UPDATE orders SET version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,o.Id,o.Version,by=a.Id}));
 public async Task RecordServiceCompletionAsync(Actor a,SalesDocument o,ServiceCompletionCommand c)
 {
  await BumpServiceOrder(a,o);await Execute("INSERT INTO service_completions(id,company_id,order_id,order_item_id,quantity,completed_date,note,created_by) VALUES(@id,@CompanyId,@OrderId,@LineId,@Quantity,@Date,@Note,@by)",new{id=Guid.NewGuid(),a.CompanyId,c.OrderId,c.LineId,c.Quantity,c.Date,c.Note,by=a.Id});
  await Audit(a,"order.service.complete",o.Id,System.Text.Json.JsonSerializer.Serialize(c));await Event(a,"order.service.complete",o.Id,o.Id);
 }
 public async Task ReverseServiceCompletionAsync(Actor a,SalesDocument o,ServiceReversalCommand c)
 {
  await BumpServiceOrder(a,o);await Execute("INSERT INTO service_completion_reversals(id,company_id,completion_id,reason,created_by) VALUES(@id,@CompanyId,@CompletionId,@Reason,@by)",new{id=Guid.NewGuid(),a.CompanyId,c.CompletionId,c.Reason,by=a.Id});
  await Audit(a,"order.service.reverse",o.Id,System.Text.Json.JsonSerializer.Serialize(c));await Event(a,"order.service.reverse",o.Id,o.Id);
 }
}
