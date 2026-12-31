using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task DeferBusinessEventAsync(Guid id,string error)=>Execute("UPDATE business_outbox SET attempts=attempts+1,next_attempt_at=now()+least(300,attempts*30+5)*interval '1 second',error_code=@error WHERE id=@id",new{id,error});
 const string Consumer="collaboration.v1";
 public Task<OutboxEvent?> NextBusinessEventAsync()=>One<OutboxEvent>("SELECT e.id,e.company_id,e.resource_id,e.event_type FROM business_outbox e WHERE e.attempts<8 AND e.next_attempt_at<=now() AND NOT EXISTS(SELECT 1 FROM business_event_deliveries d WHERE d.event_id=e.id AND d.consumer=@Consumer) ORDER BY e.created_at,e.id LIMIT 1 FOR UPDATE OF e SKIP LOCKED",new{Consumer});
 public async Task ProcessBusinessEventAsync(OutboxEvent e)
 {
  var kind=e.EventType.Split('.')[0];if(!new[]{"quotation","order","contract","shipment"}.Contains(kind)){await CompleteEvent(e);return;}
  var source=await InboxResource(e.CompanyId,kind,e.ResourceId);if(source is null){await CompleteEvent(e);return;}
  var (access,number,version,status)=source.Value;
  if(kind=="order"&&status is "closed" or "cancelled")await Execute("UPDATE delivery_work_items SET state='cancelled',version=version+1,updated_at=now() WHERE company_id=@CompanyId AND order_id=@ResourceId AND state='open'",new{e.CompanyId,e.ResourceId});
  var users=(await Query<Guid>("SELECT id FROM users WHERE company_id=@company AND active AND customer_id IS NULL",new{company=e.CompanyId})).ToArray();
  var allActors=new List<Actor>();foreach(var id in users){var actor=await ActorAsync(id);allActors.Add(actor);}
  var shipment=kind=="shipment"?await ShipmentAsync(e.CompanyId,e.ResourceId):null;
  var eligible=allActors.Where(a=>CanInbox(a,kind,access,kind=="shipment",shipment)).ToArray();
  foreach(var a in eligible.Where(a=>!e.EventType.EndsWith(".reconcile")&&!e.EventType.EndsWith(".save")&&(a.Id==access.OwnerId||access.BusinessUsers?.Contains(a.Id)==true||access.DeliveryUsers?.Contains(a.Id)==true)))
   await Execute("INSERT INTO business_notifications(id,company_id,event_id,user_id,kind,resource_id,code) VALUES(@id,@company,@event,@user,@kind,@resource,@code) ON CONFLICT(event_id,user_id) DO NOTHING",new{id=Guid.NewGuid(),company=e.CompanyId,@event=e.Id,user=a.Id,kind,resource=e.ResourceId,code=e.EventType});
  var tasks=new List<(string Code,bool Delivery)>();
  var noRemainingDelivery=false;
  if(kind is "quotation" or "order")
  {
   var doc=kind=="order"?await OrderAsync(e.CompanyId,e.ResourceId):await QuoteAsync(e.CompanyId,e.ResourceId);

   noRemainingDelivery=kind=="order"&&doc is not null&&!doc.Lines.Any(l=>l.RemainingQuantity>0);
   if(kind=="order"&&doc?.Status=="confirmed"&&!noRemainingDelivery&&(string.IsNullOrWhiteSpace(doc.Recipient)||string.IsNullOrWhiteSpace(doc.ShippingAddress)||doc.Lines.Any(l=>l.RemainingQuantity>0&&l.DeliveryDate is null)))tasks.Add(("delivery_details",true));
  }

  var noEffectiveShipment=kind=="shipment"&&status=="posted"&&!(await ShipmentAsync(e.CompanyId,e.ResourceId))!.Lines.Any(l=>l.Effective>0);

  var codes=tasks.Select(t=>t.Code).ToArray();
  await Execute("UPDATE automatic_work_items SET status=CASE WHEN code IN ('price_review','contract_approve','contract_sign','shipment_receive') OR (code='delivery_details' AND @noRemainingDelivery) THEN 'cancelled' ELSE @status END,updated_at=now(),source_version=@version WHERE company_id=@company AND kind=@kind AND resource_id=@resource AND status='open' AND code NOT LIKE 'flow/%' AND NOT(code=ANY(@codes))",new{status=status is "cancelled" or "void" or "terminated"?"cancelled":"completed",noRemainingDelivery,noEffectiveShipment,version,company=e.CompanyId,kind,resource=e.ResourceId,codes});
  foreach(var task in tasks)
  {
   var capable=allActors.Where(a=>CanInbox(a,kind,access,task.Delivery)).ToArray();
   // Delivery handlers and business owners remain independent; no implicit permission grant.
   capable=capable.Where(a=>a.Can("order.write",access)).ToArray();
   var assignee=task.Delivery?capable.FirstOrDefault(a=>access.DeliveryUsers?.Contains(a.Id)==true)?.Id:capable.FirstOrDefault(a=>a.Id==access.OwnerId)?.Id;
   await Execute("""
    INSERT INTO automatic_work_items(id,company_id,kind,resource_id,code,delivery,assignee_id,status,source_version)
    VALUES(@id,@company,@kind,@resource,@code,@delivery,@assignee,'open',@version)
    ON CONFLICT(company_id,kind,resource_id,code) DO UPDATE SET cycle=automatic_work_items.cycle+CASE WHEN automatic_work_items.status<>'open' THEN 1 ELSE 0 END,status='open',assignee_id=excluded.assignee_id,source_version=excluded.source_version,updated_at=now()
    """,new{id=Guid.NewGuid(),company=e.CompanyId,kind,resource=e.ResourceId,code=task.Code,delivery=task.Delivery,assignee,version});
  }
  await ReconcileFlowTasksAsync(e.CompanyId,kind,e.ResourceId,version,status,allActors,noEffectiveShipment);
  if(kind=="order")foreach(var childKind in new[]{"contract","shipment"}){var select=childKind=="contract"?"SELECT id FROM contracts":"SELECT shipment_id FROM shipment_source_orders";foreach(var child in await Query<Guid>(select+" WHERE company_id=@CompanyId AND order_id=@ResourceId",new{e.CompanyId,e.ResourceId}))await ProcessBusinessEventAsync(new(){Id=e.Id,CompanyId=e.CompanyId,ResourceId=child,EventType=childKind+".reconcile"});}
  await CompleteEvent(e);
 }
 static string FlowTaskPrefix(Guid definition,string stage)=>$"flow/{definition}/{stage}/";
 sealed class FlowTaskStage{public Guid DefinitionId{get;set;}public string Stage{get;set;}="";}
 async Task ReconcileFlowTasksAsync(Guid company,string kind,Guid resource,long version,string status,IReadOnlyList<Actor> actors,bool noEffectiveShipment)
 {
  var codes=new List<string>();string? currentStage=null;
  var stage=await One<FlowTaskStage>("""
   SELECT i.definition_id,i.stage FROM document_flow_instances i
   LEFT JOIN quotations q ON q.deleted_at IS NULL AND q.company_id=i.company_id AND q.id=i.document_id AND i.kind='quotation'
   LEFT JOIN quotation_versions qv ON qv.company_id=q.company_id AND qv.quotation_id=q.id AND qv.revision=q.current_revision
   LEFT JOIN contracts c ON c.company_id=i.company_id AND c.id=i.document_id AND i.kind='contract'
   LEFT JOIN contract_versions cv ON cv.company_id=c.company_id AND cv.contract_id=c.id AND cv.revision=c.current_revision
   WHERE i.company_id=@company AND i.kind=@kind AND i.document_id=@resource
   AND (i.document_version_id IS NULL OR i.document_version_id=coalesce(qv.id,cv.id))
   """,new{company,kind,resource});
  if(stage is not null)currentStage=FlowTaskPrefix(stage.DefinitionId,stage.Stage);
  if(status is not ("closed" or "cancelled" or "void" or "terminated"))foreach(var actor in actors)
  {
   IReadOnlyList<DocumentFlowAvailableAction> actions;
   try{actions=await DocumentFlowService.GetAvailableActionsWithinAsync(this,actor,new(kind,resource));}
   catch(RuleViolation ex)when(ex.Code=="access_denied"){continue;}
   var suggested=actions.Where(a=>a.Suggested).ToArray();if(suggested.Length==0)continue;
   var first=suggested[0];currentStage=FlowTaskPrefix(first.DefinitionId,first.From);
   var code=currentStage+actor.Id;codes.Add(code);var title=first.FromLabel+" · "+string.Join(" / ",suggested.Select(a=>a.Label).Distinct());
   await Execute("""
    INSERT INTO automatic_work_items(id,company_id,kind,resource_id,code,title,delivery,assignee_id,status,source_version)
    VALUES(@id,@company,@kind,@resource,@code,@title,@delivery,@assignee,'open',@version)
    ON CONFLICT(company_id,kind,resource_id,code) DO UPDATE SET cycle=automatic_work_items.cycle+CASE WHEN automatic_work_items.status<>'open' THEN 1 ELSE 0 END,status='open',title=excluded.title,assignee_id=excluded.assignee_id,source_version=excluded.source_version,updated_at=now()
    """,new{id=Guid.NewGuid(),company,kind,resource,code,title,delivery=kind=="shipment",assignee=actor.Id,version});
  }
  await Execute("""
   UPDATE automatic_work_items SET status=CASE WHEN @noEffectiveShipment OR @status IN ('cancelled','void','terminated') OR @currentStage::text IS NULL OR starts_with(code,@currentStage) THEN 'cancelled' ELSE 'completed' END,source_version=@version,updated_at=now()
   WHERE company_id=@company AND kind=@kind AND resource_id=@resource AND status='open' AND code LIKE 'flow/%' AND NOT(code=ANY(@codes))
   """,new{company,kind,resource,status,version,noEffectiveShipment,currentStage,codes=codes.ToArray()});
 }
 async Task ReconcileBusinessTasksAsync(Guid company)
 {
  await Execute("""
   INSERT INTO business_outbox(id,company_id,event_type,resource_id,payload)
   SELECT gen_random_uuid(),company_id,'order.reconcile',id,'{}'::jsonb FROM orders WHERE deleted_at IS NULL AND company_id=@company
   UNION ALL SELECT gen_random_uuid(),company_id,'quotation.reconcile',id,'{}'::jsonb FROM quotations WHERE deleted_at IS NULL AND company_id=@company
   UNION ALL SELECT gen_random_uuid(),company_id,'contract.reconcile',id,'{}'::jsonb FROM contracts WHERE company_id=@company
   UNION ALL SELECT gen_random_uuid(),company_id,'shipment.reconcile',id,'{}'::jsonb FROM shipments WHERE company_id=@company
   """,new{company});
 }
 Task CompleteEvent(OutboxEvent e)=>Execute("INSERT INTO business_event_deliveries(event_id,consumer) VALUES(@Id,@Consumer) ON CONFLICT DO NOTHING; UPDATE business_outbox SET processed_at=now() WHERE id=@Id",new{e.Id,Consumer});
 async Task<(ResourceAccess Access,string Number,long Version,string Status)?> InboxResource(Guid company,string kind,Guid id)
 {
  if(kind=="shipment"){var s=await ShipmentAsync(company,id);if(s is null)return null;var o=s.OrderId is Guid oid?await OrderAsync(company,oid,false):null;return(s.Access,s.Number,s.Version,o?.Status is "closed" or "cancelled"?o.Status:s.Status);}
  if(kind=="contract"){var c=await ContractAsync(company,id,amounts:false);return c is null?null:(c.Access,c.Number,c.Version,c.OrderStatus is "closed" or "cancelled"?c.OrderStatus:c.Status);}
  var d=kind=="order"?await OrderAsync(company,id,false):await QuoteAsync(company,id,amounts:false);return d is null?null:(d.Access,d.Number,d.Version,d.Status);
 }
 static bool CanInbox(Actor a,string kind,ResourceAccess access,bool delivery,Shipment? shipment=null)=>kind=="shipment"?shipment?.CanView(a)==true:a.Can(kind+".view",access)&&(delivery||a.Can(kind+".amount.read",access));
 string InboxAllowed(Actor a,string kind,string alias,bool delivery)
 {
  if(kind=="shipment")return ShipmentAccessSql(a);
  return AccessSql(a,kind+".view",alias,kind=="order",kind)+(delivery?"":" AND "+AccessSql(a,kind+".amount.read",alias,false,kind));
 }
 async Task<string[]> FlowInboxCodesAsync(Actor a)
 {
  var codes=new List<string>();var targets=await Query<FlowTaskTarget>("SELECT DISTINCT kind,resource_id FROM automatic_work_items WHERE company_id=@CompanyId AND assignee_id=@Id AND status='open' AND code LIKE 'flow/%'",new{a.CompanyId,a.Id});
  foreach(var target in targets)
  {
   try{var action=(await DocumentFlowService.GetAvailableActionsWithinAsync(this,a,new(target.Kind,target.ResourceId))).FirstOrDefault(x=>x.Suggested);if(action is not null)codes.Add(FlowTaskPrefix(action.DefinitionId,action.From)+a.Id);}
   catch(RuleViolation ex)when(ex.Code=="access_denied"){}
  }
  return codes.ToArray();
 }
 sealed class FlowTaskTarget{public string Kind{get;set;}="";public Guid ResourceId{get;set;}}
 public async Task<PageResult<InboxEntry>> InboxPageAsync(Actor a,ListQuery q,bool tasks,bool history)
 {
  var flowCodes=tasks&&!history?await FlowInboxCodesAsync(a):Array.Empty<string>();
  var views=new List<string>();
  foreach(var kind in new[]{"quotation","order","contract","shipment"})
  {
   var source=kind=="shipment"?"shipments s LEFT JOIN orders o ON o.company_id=s.company_id AND o.id=s.order_id LEFT JOIN loans l ON l.company_id=s.company_id AND l.id=s.loan_id":(kind=="quotation"?"quotations":kind=="order"?"orders":"contracts")+" d";
   var resource=kind=="shipment"?"s.id":"d.id";var number=kind=="shipment"?"s.number":"d.number";
   var allowed=tasks?"((i.delivery AND "+InboxAllowed(a,kind,"d",true)+") OR (NOT i.delivery AND "+InboxAllowed(a,kind,"d",false)+"))":InboxAllowed(a,kind,"d",kind=="shipment");
   var fields=tasks?"i.status,i.delivery":"CASE WHEN i.read_at IS NULL THEN 'open' ELSE 'completed' END AS status,false AS delivery";
   var filter=tasks?(history?"":" AND i.status='open'")+" AND (i.assignee_id=@Id OR i.assignee_id IS NULL)"+(history?"":" AND (i.code NOT LIKE 'flow/%' OR i.code=ANY(@flowCodes))"):" AND i.user_id=@Id AND i.dismissed_at IS NULL"+(history?"":" AND i.read_at IS NULL");
   if(kind is "order" or "quotation")filter+=" AND d.deleted_at IS NULL";
   views.Add($"SELECT i.id,i.kind,i.resource_id,{number} number,i.code,{fields},i.created_at,'business'::text source,{(tasks?"i.title":"''::text")} title,NULL::date due_date FROM {(tasks?"automatic_work_items":"business_notifications")} i JOIN {source} ON i.company_id={(kind=="shipment"?"s":"d")}.company_id AND i.resource_id={resource} WHERE i.company_id=@CompanyId AND i.kind='{kind}' AND {allowed}{filter}");
  }
  if(tasks)
  {
   views.Add("SELECT w.id,'order' kind,w.order_id resource_id,d.number,'manual_delivery' code,w.state status,true delivery,w.created_at,'business'::text source,w.title,w.due_date FROM delivery_work_items w JOIN orders d ON d.deleted_at IS NULL AND d.company_id=w.company_id AND d.id=w.order_id WHERE w.company_id=@CompanyId AND w.assignee_id=@Id AND "+AccessSql(a,"order.view","d",true,"order")+(history?"":" AND w.state='open'"));
   foreach(var kind in new[]{"quotation","order","contract"})
    views.Add($"SELECT w.id,w.kind,w.document_id resource_id,d.number,'manual_business' code,w.status,false delivery,w.created_at,'workitem'::text source,w.title,w.due_date FROM work_items w JOIN {new BusinessTarget(kind,Guid.Empty).Table} d ON d.company_id=w.company_id AND d.id=w.document_id WHERE w.company_id=@CompanyId AND w.kind='{kind}' AND w.assignee_id=@Id AND {WorkItemAllowed(a,kind)}"+(history?"":" AND w.status='open'"));
  }
  else views.Add("SELECT n.id,'conversation' kind,n.conversation_id resource_id,c.title number,CASE WHEN n.kind='mention' THEN 'conversation_mentioned' ELSE 'conversation_joined' END code,CASE WHEN n.read_at IS NULL THEN 'open' ELSE 'completed' END status,false delivery,n.created_at,'conversation'::text source,''::text title,NULL::date due_date FROM conversation_notices n JOIN agent_conversations c ON c.company_id=n.company_id AND c.id=n.conversation_id WHERE n.company_id=@CompanyId AND n.user_id=@Id AND n.dismissed_at IS NULL AND "+ConversationNoticeVisible+(history?"":" AND n.read_at IS NULL"));
  if(!tasks&&!a.IsCustomer)views.Add("SELECT r.id,'automation' kind,r.id resource_id,r.name number,'automation_result' code,CASE WHEN r.read_at IS NULL THEN 'open' ELSE 'completed' END status,false delivery,r.scheduled_for created_at,'scheduled'::text source,r.summary title,NULL::date due_date FROM agent_scheduled_runs r WHERE r.company_id=@CompanyId AND r.owner_id=@Id AND r.dismissed_at IS NULL AND "+ScheduledInboxResult+(history?"":" AND r.read_at IS NULL"));
  var sql=string.Join(" UNION ALL ",views);var args=new{a.CompanyId,a.Id,flowCodes,offset=(q.Page-1)*q.PageSize,q.PageSize,q.Search,pattern=Pattern(q.Search)};
  const string search=" WHERE (@Search='' OR number ILIKE @pattern ESCAPE '!' OR title ILIKE @pattern ESCAPE '!')";
  var total=await One<long>("SELECT count(*) FROM ("+sql+") entries"+search,args);
  return new(await Query<InboxEntry>("SELECT entries.*,notice.turn_id FROM ("+sql+") entries LEFT JOIN conversation_notices notice ON entries.source='conversation' AND notice.id=entries.id"+search+" ORDER BY "+(tasks?"due_date NULLS LAST,":"")+"entries.created_at DESC,entries.id LIMIT @PageSize OFFSET @offset",args),total,q.Page,q.PageSize);
 }
 public async Task MarkNotificationAsync(Actor a,Guid id,string source="business")
 {
  if(source=="scheduled"){await ReadScheduledRunAsync(a,id,false);return;}
  await CheckNotification(a,id,source);
  await Execute("UPDATE "+NotificationTable(source)+" SET read_at=coalesce(read_at,now()) WHERE company_id=@CompanyId AND user_id=@Id AND id=@notification AND dismissed_at IS NULL",new{a.CompanyId,a.Id,notification=id});
 }
 public async Task DismissNotificationAsync(Actor a,Guid id,string source)
 {
  if(source=="scheduled"){await ReadScheduledRunAsync(a,id,true);return;}
  await CheckNotification(a,id,source);
  await Execute("UPDATE "+NotificationTable(source)+" SET dismissed_at=coalesce(dismissed_at,now()) WHERE company_id=@CompanyId AND user_id=@Id AND id=@notification",new{a.CompanyId,a.Id,notification=id});
 }
 static string NotificationTable(string source)=>source switch{"business"=>"business_notifications","conversation"=>"conversation_notices",_=>throw new RuleViolation("通知来源无效。")};
 async Task CheckNotification(Actor a,Guid id,string source)
 {
  if(source=="conversation")
  {
   if(!await One<bool>("SELECT EXISTS(SELECT 1 FROM conversation_notices WHERE company_id=@CompanyId AND user_id=@Id AND id=@notice AND dismissed_at IS NULL)",new{a.CompanyId,a.Id,notice=id}))throw new RuleViolation("提醒不存在或不可访问。");
   return;
  }
  if(source!="business")throw new RuleViolation("通知来源无效。");
  var n=await One<InboxEntry>("SELECT id,kind,resource_id FROM business_notifications WHERE company_id=@CompanyId AND user_id=@Id AND id=@notification AND dismissed_at IS NULL",new{a.CompanyId,a.Id,notification=id})??throw new RuleViolation("提醒不存在或不可访问。");
  var resource=await InboxResource(a.CompanyId,n.Kind,n.ResourceId);if(resource is null||!CanInbox(a,n.Kind,resource.Value.Access,n.Kind=="shipment",n.Kind=="shipment"?await ShipmentAsync(a.CompanyId,n.ResourceId):null))throw new RuleViolation("提醒不存在或不可访问。");
 }
}
