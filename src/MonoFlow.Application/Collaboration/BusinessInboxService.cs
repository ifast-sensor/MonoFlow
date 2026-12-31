using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class InboxEntry
{
 public Guid Id{get;set;}public string Kind{get;set;}="";public Guid ResourceId{get;set;}public string Number{get;set;}="";
 public string Code{get;set;}="";public string Status{get;set;}="open";public bool Delivery{get;set;}public DateTimeOffset CreatedAt{get;set;}
 public string Source{get;set;}="business";public string Title{get;set;}="";public DateOnly? DueDate{get;set;}
 public Guid? TurnId{get;set;}
 public string Url=>Source=="scheduled"?"/scheduled-tasks?view=runs&run="+Id:Kind=="conversation"?"/xiaoyi/"+ResourceId+(TurnId.HasValue?"?message="+TurnId:""):"/"+(Kind switch{"quotation"=>"quotations","order"=>"orders","contract"=>"contracts","shipment"=>"shipments",_=>throw new RuleViolation("单据类型无效。")})+"/"+ResourceId+(Source=="workitem"||Code=="manual_delivery"?"?section=activity":Code=="delivery_details"?"?section=delivery":"");
}
public sealed record InboxPreview(PageResult<InboxEntry> Tasks,PageResult<InboxEntry> Notifications);
public sealed record InboxSelection(Guid Id,string Source);
public sealed class OutboxEvent{public Guid Id{get;set;}public Guid CompanyId{get;set;}public Guid ResourceId{get;set;}public string EventType{get;set;}="";}
public partial interface IWorkspace
{
 Task<OutboxEvent?> NextBusinessEventAsync();
 Task DeferBusinessEventAsync(Guid id,string error);
 Task ProcessBusinessEventAsync(OutboxEvent message);
 Task<PageResult<InboxEntry>> InboxPageAsync(Actor actor,ListQuery query,bool tasks,bool history);
 Task MarkNotificationAsync(Actor actor,Guid id,string source="business");
 Task DismissNotificationAsync(Actor actor,Guid id,string source);
}
public sealed class BusinessEventProcessor(IUnitOfWork database)
{
 public async Task<bool> ProcessOneAsync()
 {
  OutboxEvent? claimed=null;
  try{return await database.RunBusinessAsync(async db=>{claimed=await db.NextBusinessEventAsync();if(claimed is null)return false;await db.LockSalesAsync(claimed.CompanyId);await db.ProcessBusinessEventAsync(claimed);return true;});}
  catch(Exception ex)when(claimed is not null){await database.RunBusinessAsync(async db=>{await db.DeferBusinessEventAsync(claimed.Id,ex.GetType().Name);return true;});return false;}
 }
}
public sealed class BusinessInboxService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public event Action? Changed;
 public Task<PageResult<InboxEntry>> PageAsync(ListQuery query,bool tasks=false,bool history=false)=>run.Query((db,a)=>{query.Validate();return db.InboxPageAsync(a,query,tasks,history);});
 public Task<InboxPreview> PreviewAsync()=>run.Query(async(db,a)=>new InboxPreview(await db.InboxPageAsync(a,new(){PageSize=6},true,false),await db.InboxPageAsync(a,new(){PageSize=6},false,false)));
 public async Task MarkReadAsync(Guid id,string source="business"){await run.Write(async(db,a)=>{await db.MarkNotificationAsync(a,id,source);return true;});Changed?.Invoke();}
 public Task MarkReadManyAsync(IReadOnlyList<InboxSelection> entries)=>ChangeMany(entries,false);
 public Task DeleteManyAsync(IReadOnlyList<InboxSelection> entries)=>ChangeMany(entries,true);
 async Task ChangeMany(IReadOnlyList<InboxSelection> entries,bool delete)
 {
  if(entries.Count is <1 or >100||entries.Any(e=>e.Id==Guid.Empty||e.Source is not ("business" or "conversation" or "scheduled")))throw new RuleViolation("请选择当前页的有效通知，最多 100 条。");
  await run.Write(async(db,a)=>{foreach(var entry in entries.Distinct()){if(delete)await db.DismissNotificationAsync(a,entry.Id,entry.Source);else await db.MarkNotificationAsync(a,entry.Id,entry.Source);}return true;});
  Changed?.Invoke();
 }
}
