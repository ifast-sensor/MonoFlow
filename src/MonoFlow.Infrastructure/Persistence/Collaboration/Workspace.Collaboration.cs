using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 private async Task<HashSet<Guid>> BusinessUsersAsync(Guid company,string kind,Guid id)=>(await Query<Guid>("SELECT user_id FROM document_participants WHERE company_id=@company AND kind=@kind AND document_id=@id",new{company,kind,id})).ToHashSet();
 private async Task<ILookup<Guid,Guid>> BusinessUsersAsync(Guid company,string kind,Guid[] ids)
 {
  var participants=await Query<(Guid DocumentId,Guid UserId)>(
   "SELECT document_id,user_id FROM document_participants WHERE company_id=@company AND kind=@kind AND document_id=ANY(@ids)",new{company,kind,ids});
  return participants.ToLookup(p=>p.DocumentId,p=>p.UserId);
 }
 public async Task<CollaborationDocument?> CollaborationDocumentAsync(Guid company,BusinessTarget t)
 {
  t.Validate();if(t.Kind=="contract"){var c=await ContractAsync(company,t.Id,amounts:false);return c is null?null:new(t,c.Number,c.Version,c.OrderStatus is "closed" or "cancelled"?c.OrderStatus:c.Status,c.Access);}
  var d=t.Kind=="order"?await OrderAsync(company,t.Id,false):await QuoteAsync(company,t.Id,amounts:false);return d is null?null:new(t,d.Number,d.Version,d.Status,d.Access);
 }
 public Task<IReadOnlyList<HandoffInfo>> HandoffsAsync(Guid company,BusinessTarget target)=>Query<HandoffInfo>("SELECT u.name,h.reason,h.created_at FROM document_handoffs h JOIN users u ON u.company_id=h.company_id AND u.id=h.changed_by WHERE h.company_id=@company AND h.kind=@Kind AND h.document_id=@Id ORDER BY h.created_at DESC,h.id LIMIT 20",new{company,target.Kind,target.Id});
 public async Task ShareDocumentAsync(Actor a,CollaborationDocument d,DocumentSharing cmd)
 {
  Changed(await Execute($"UPDATE {cmd.Target.Table} SET owner_id=@OwnerId,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@company AND id=@id AND version=@Version",new{cmd.OwnerId,by=a.Id,company=a.CompanyId,id=cmd.Target.Id,cmd.Version}));
  await Execute("DELETE FROM document_participants WHERE company_id=@company AND kind=@kind AND document_id=@id",new{company=a.CompanyId,kind=cmd.Target.Kind,id=cmd.Target.Id});
  foreach(var user in cmd.Members)await Execute($"INSERT INTO document_participants(company_id,{cmd.Target.Kind}_id,user_id) VALUES(@company,@id,@user)",new{company=a.CompanyId,id=cmd.Target.Id,user});
  await Event(a,cmd.Target.Kind+".share",cmd.Target.Id,Guid.Empty);await Audit(a,cmd.Target.Kind+".share",cmd.Target.Id,JsonSerializer.Serialize(new{before=new{owner=d.Access.OwnerId,members=d.Access.BusinessUsers?.Order().ToArray()},after=new{owner=cmd.OwnerId,members=cmd.Members.Order().ToArray()},reasonRecorded=true}));
  // Free-form change reasons may contain prices; retain them only in the protected business record.
  await Execute($"INSERT INTO document_handoffs(id,company_id,{cmd.Target.Kind}_id,changed_by,reason) VALUES(@id,@company,@document,@by,@Reason)",new{id=Guid.NewGuid(),company=a.CompanyId,kind=cmd.Target.Kind,document=cmd.Target.Id,by=a.Id,cmd.Reason});
 }
 string WorkItemAllowed(Actor a,string kind)=>AccessSql(a,kind+".view","d",kind=="order")+" AND "+AccessSql(a,kind+".amount.read","d",kind=="order");
 public Task<PageResult<WorkItem>> WorkItemPageAsync(Actor a,ListQuery q,BusinessTarget? target,bool mine,string status)
 {
  var unions=new[]{"quotation","order","contract"}.Select(kind=>{
   var table=new BusinessTarget(kind,Guid.Empty).Table;
   var allowed=WorkItemAllowed(a,kind);
   return $"SELECT w.*,d.number,u.name AS assignee_name FROM work_items w JOIN {table} d ON d.company_id=w.company_id AND d.id=w.document_id JOIN users u ON u.company_id=w.company_id AND u.id=w.assignee_id WHERE w.company_id=@CompanyId AND w.kind='{kind}' AND {allowed}";
  });
  return PageAsync<WorkItem>("*","FROM ("+string.Join(" UNION ALL ",unions)+") visible","(@kind::text IS NULL OR kind=@kind AND document_id=@document) AND (NOT @mine OR assignee_id=@Id) AND (@status='all' OR status=@status) AND (@Search='' OR title ILIKE @pattern ESCAPE '!')","due_date NULLS LAST,created_at,id",new{a.CompanyId,a.Id,kind=target?.Kind,document=target?.Id,mine,status,q.Search,pattern=Pattern(q.Search)},q);
 }
 public Task<WorkItem?> WorkItemAsync(Guid company,Guid id)=>One<WorkItem>("SELECT * FROM work_items WHERE company_id=@company AND id=@id",new{company,id});
 public async Task<Guid> CreateWorkItemAsync(Actor a,WorkItemCreate cmd)
 {
  var id=Guid.NewGuid();await Execute($"INSERT INTO work_items(id,company_id,{cmd.Target.Kind}_id,assignee_id,created_by,title,due_date) VALUES(@id,@company,@document,@AssigneeId,@by,@Title,@DueDate)",new{id,company=a.CompanyId,document=cmd.Target.Id,cmd.AssigneeId,by=a.Id,cmd.Title,cmd.DueDate});
  await QueueWeixinNotificationAsync(cmd.AssigneeId,new("workitem",id));
  await Audit(a,"workitem.create",id,JsonSerializer.Serialize(new{kind=cmd.Target.Kind,document=cmd.Target.Id,cmd.AssigneeId}));return id;
 }
 public async Task EndWorkItemAsync(Actor a,WorkItem item,WorkItemAction cmd)
 {
  Changed(await Execute("UPDATE work_items SET status=@status,result=@Result,ended_at=now(),ended_by=@by,updated_at=now(),version=version+1 WHERE company_id=@company AND id=@Id AND version=@Version",new{status=cmd.Action=="complete"?"completed":"cancelled",cmd.Result,by=a.Id,company=a.CompanyId,cmd.Id,cmd.Version}));
  await Audit(a,"workitem."+cmd.Action,item.Id,JsonSerializer.Serialize(new{before=item.Status,after=cmd.Action,resultRecorded=true}));
 }
}
