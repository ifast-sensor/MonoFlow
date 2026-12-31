using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
// Collaboration, delivery, work items and comments. Every write is a confirmed proposal; the reads only
// ever expose what the current audience may already see.
public sealed record AgentSharingInput(string TargetType,Guid Id,long Version,Guid OwnerId,Guid[] Members,string Reason);
public sealed record AgentWorkItemInput(string Action,string Kind,Guid DocumentId,Guid AssigneeId,string Title,DateOnly? DueDate,Guid Id,long Version,string Result){public bool AddMember{get;init;}public string Reason{get;init;}="";}
public sealed record AgentDeliveryInput(string Action,Guid OrderId,long Version,Guid[] Users,string Reason,Guid AssigneeId,string Title,string Note,DateOnly? DueDate,Guid WorkId){public bool AddMember{get;init;}}
public sealed record AgentCommentInput(string Kind,Guid Id,Guid CommentId,long Version,string Body);
public sealed record AgentAttachmentInput(string Action,Guid AttachmentId,long Version,string Reason,Guid ShipmentId,Guid FileId)
{
 public Guid UploadFileId{get;init;}
 public string UploadSha256{get;init;}="";
 public Guid ConversationId{get;init;}
}
public sealed partial class AgentService
{
 static void AddCollaborationTools(Actor a,List<AgentTool> tools)
 {
  if(a.Has("document.share"))tools.Add(new("prepare_sharing","准备客户或单据的负责人及协作人变更，确认后仅更新该对象的共享范围。ownerId、members 来自 search_people；members 是完整名单，可清空，不含负责人，最多50人。改负责人需对象写权限，变更必须填 reason；不授予角色权限，也不共享关联客户或历史单据。客户字段用 prepare_customer_update，成交内容用 prepare_order_update/prepare_quotation_update。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"targetType":{"type":"string","enum":["customer","quotation","order","contract"]},"id":{"type":"string","format":"uuid"},"ownerId":{"type":"string","format":"uuid","description":"变更后的负责人，必须是 search_people 返回的启用账号"},"members":{"type":"array","maxItems":50,"uniqueItems":true,"items":{"type":"string","format":"uuid"},"description":"变更后的完整协作人列表，可空数组；不能包含负责人"},"reason":{"type":"string","minLength":1,"maxLength":500}},"required":["targetType","id","ownerId","members","reason"]}""")));
  if(a.Has("workitem.assign")||a.Has("workitem.complete")){
   tools.Add(new("prepare_work_item","准备商务待办 create/complete/cancel，确认后保存，不改变单据状态。create 先读单据，assigneeId 来自 search_people，可带单据和 taskType=business 预检；需查看、金额和处理权限。明确 addMember=true 并填 reason，可在同一事务加入协作并建任务，不授予角色权限。complete 仅执行人填写结果；cancel 需指派权限及原因，两者使用 list_work_items 返回的 id；版本由服务端核对。单据阶段动作用 prepare_business_action。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"addMember":{"type":"boolean","description":"仅创建任务：明确确认同时加入对应协作范围，默认 false"},"action":{"type":"string","enum":["create","complete","cancel"]},"kind":{"type":["string","null"],"enum":["quotation","order","contract",null],"description":"仅 create：单据类型"},"documentId":{"type":["string","null"],"format":"uuid","description":"仅 create：已查询单据的 UUID"},"assigneeId":{"type":["string","null"],"format":"uuid","description":"仅 create：search_people 返回的执行人"},"title":{"type":["string","null"],"maxLength":100,"description":"仅 create：待办内容"},"dueDate":{"type":["string","null"],"format":"date","description":"仅 create：可选截止日期 yyyy-MM-dd"},"workItemId":{"type":["string","null"],"format":"uuid","description":"仅 complete/cancel：待办列表返回的 id"},"reason":{"type":["string","null"],"maxLength":500,"description":"addMember=true 时必填的协作变更说明"},"result":{"type":["string","null"],"maxLength":1000,"description":"仅 complete/cancel：处理结果或取消原因"}},"required":["action"]}""")));
  }
  if(a.Has("order.view")){
   if(a.Has("document.share")||a.Has("deliverywork.assign")||a.Has("deliverywork.complete"))tools.Add(new("prepare_delivery_action","准备订单交付变更，确认后保存。assign_members：需 reason。补充经办人时用 addMember=true，只传新增人员；替换或清空名单才提交完整 users。create_work：仅已确认订单，执行人需订单查看和交付处理权限，无需金额权限；用 search_people 的 taskType=delivery 预检，明确 addMember=true 和 reason 可同时加入交付经办人。所有人员来自 search_people。complete_work：仅执行人，需 note 及 get_order_delivery 返回的 workId；版本由服务端核对。先 get_order 读取订单；状态动作用 prepare_business_action，成交用 prepare_order_update，发货物流用 prepare_shipment_update。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"addMember":{"type":"boolean","description":"assign_members 为 true 时只追加 users；create_work 为 true 时将执行人加入交付成员。默认 false"},"action":{"type":"string","enum":["assign_members","create_work","complete_work"]},"orderId":{"type":"string","format":"uuid"},"users":{"type":["array","null"],"maxItems":50,"uniqueItems":true,"items":{"type":"string","format":"uuid"},"description":"仅 assign_members：追加模式传拟新增人员，否则传变更后的完整名单，可清空"},"reason":{"type":["string","null"],"maxLength":1000,"description":"assign_members 或 create_work 且 addMember=true 时的指派说明"},"assigneeId":{"type":["string","null"],"format":"uuid","description":"仅 create_work：search_people 返回的交付成员"},"title":{"type":["string","null"],"maxLength":160,"description":"仅 create_work：交付事项"},"note":{"type":["string","null"],"maxLength":2000,"description":"create_work 的备注；complete_work 的处理说明"},"dueDate":{"type":["string","null"],"format":"date","description":"仅 create_work：可选截止日期 yyyy-MM-dd"},"workId":{"type":["string","null"],"format":"uuid","description":"仅 complete_work：交付待办 id"}},"required":["action","orderId"]}""")));
  }
  if(new[]{"quotation","order","contract","shipment"}.Any(k=>a.Has(k+".attachment.read")))
   tools.Add(new("prepare_attachment_action","准备单据附件操作。replace 用 attachmentId 指定旧附件；fileId 指定已关联到单据的新附件，或 uploadFileId 指定当前会话文件清单中的新文件并填写 reason。"+AttachmentService.ContractReplacementDescription+AttachmentService.ReplacementDescription+AttachmentService.ReplacedCleanupDescription+"。cleanup_replaced 使用 attachmentId 和 reason 清理旧文件。新增合同原件等附件用 prepare_file_attachment，不改变单据状态。remove 使用详情附件清单返回的 attachmentId 并填写移除原因，删除附件关联且不可恢复，操作记入审计，无其他引用的文件由统一回收任务释放空间；作为合同批准、签署或签收证据的附件不能移除，单据状态和版本不满足时也不能移除。link_receipt 只在发货单已登记签收后使用，fileId 必须是该发货单当前版本未移除的“签字回单”附件；只上传文件不等于登记签收。含价格附件需要金额权限。提交后按附件和单据版本重新校验。新增附件用 prepare_file_attachment；登记签署和签收用 prepare_business_action；",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"action":{"type":"string","enum":["remove","link_receipt","replace","cleanup_replaced"]},"attachmentId":{"type":["string","null"],"format":"uuid","description":"remove、replace、cleanup_replaced：单据详情附件清单返回的旧附件 UUID"},"reason":{"type":["string","null"],"maxLength":500,"description":"移除、替换或清理原因"},"shipmentId":{"type":["string","null"],"format":"uuid","description":"仅 link_receipt：已查询发货单 UUID"},"fileId":{"type":["string","null"],"format":"uuid","description":"link_receipt 的回单或 replace 的已关联新附件 UUID"},"uploadFileId":{"type":["string","null"],"format":"uuid","description":"仅 replace：当前会话文件清单中的新文件 id；用于合同正文或双方签署件更正，直接归档合同尚未关联的原件也可使用，与 fileId 二选一"}},"required":["action"]}""")));
  if(a.Has("document.comment")){
   tools.Add(new("prepare_document_comment","记录报价、订单或合同的补充说明、变更经过，或修改本人评论；不修改成交字段和单据状态。新增只需已查询单据，无需先查评论列表。群聊执行人需要评论权限，其他成员仅需单据及金额查看权。评论被拒须按反馈核对权限、引用或作者；不能改建待办来替代原记录。新增时 commentId=null，由系统生成；修改时使用评论列表返回的 id，且只能修改本人评论；版本由服务端核对。正文必填，最多 2000 字。评论不是审批意见；需要审核、退回或业务动作时使用 prepare_business_action；流程记录用 get_document_history。提交后按单据和评论版本重新校验。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":["quotation","order","contract"]},"id":{"type":"string","format":"uuid"},"commentId":{"type":["string","null"],"format":"uuid","description":"新增填 null；修改使用评论列表返回的 id"},"body":{"type":"string","minLength":1,"maxLength":2000}},"required":["kind","id","body"]}""")));
  }
 }
 // ---- shared helpers ----
 // 单据加载与查看授权只保留 DocumentFlowService.SubjectAsync 一处，工具只取需要的字段。
 static Task<FlowSubject> DocumentSubject(IWorkspace db,Actor a,string kind,Guid id)=>DocumentFlowService.SubjectAsync(db,a,new(kind,id));
 static async Task<(ResourceAccess Access,string Number,long Version,string Status)> DocumentRef(IWorkspace db,Actor a,string kind,Guid id)
 {
  var subject=await DocumentSubject(db,a,kind,id);return(subject.Access,subject.Number,subject.Version,subject.Status);
 }
 static async Task<IReadOnlyList<object>> PeopleView(IWorkspace db,Guid company,IEnumerable<Guid> ids)
 {
  var people=await db.PeopleAsync(company,ids.Distinct().ToArray());
  return people.Select(p=>(object)new{p.Id,p.Name,p.Active}).ToArray();
 }
 static JsonElement Snapshot(object value)=>AgentJson.Snapshot(value);
 static JsonElement NullSnapshot=>AgentJson.NullSnapshot;
 static string? OptionalText(JsonElement args,string key){if(!args.TryGetProperty(key,out var value)||value.ValueKind==JsonValueKind.Null)return null;return ReadText(value,"$."+key);}
 static Guid[] ReadIdArray(JsonElement args,string key,string path)
 {
  var node=args.GetProperty(key);if(node.ValueKind!=JsonValueKind.Array)throw ArgumentError(path,"UUID 数组；没有成员时填 []",node);
  var ids=new List<Guid>();var index=0;foreach(var value in node.EnumerateArray())ids.Add(ReadReference(value,$"{path}[{index++}]"));
  if(ids.Distinct().Count()!=ids.Count)throw new ToolArgumentsException(path,expected:"互不重复的 UUID",actual:"存在重复");
  return[..ids];
 }
 static (string Kind,Guid Id)? ReadTarget(JsonElement args)
 {
  if(!args.TryGetProperty("kind",out var kindNode)||kindNode.ValueKind==JsonValueKind.Null)return null;
  if(!args.TryGetProperty("documentId",out var idNode)||idNode.ValueKind==JsonValueKind.Null)throw new ToolArgumentsException("$.documentId",expected:"与 kind 同时提供的已查询单据 id");
  return(ReadText(kindNode,"$.kind"),ReadReference(idNode,"$.documentId"));
 }
 // ---- reads ----
 internal static async Task<(string Text,bool Prepared)> QueryDocumentCollaboration(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"kind","id");var kind=ReadText(args.GetProperty("kind"),"$.kind");if(kind is not("quotation" or "order" or "contract"))throw new ToolArgumentsException("$.kind",expected:"quotation、order 或 contract");var id=ReadReference(args.GetProperty("id"),"$.id");
  var info=await CollaborationService.InspectWithinAsync(db,a,audience,new(kind,id));
  var money=ResourceAuthorization.For(kind,info.Document.Access).CanAll(audience,kind+".amount.read");Remember(guard,kind,id,info.Document.Number,money);
  var result=new{kind,document=new{id,number=info.Document.Number,version=info.Document.Version,status=info.Document.Status},owner=new{id=info.Document.Access.OwnerId,name=info.People.SingleOrDefault(p=>p.Id==info.Document.Access.OwnerId)?.Name??""},members=info.People.Select(p=>new{p.Id,p.Name,p.Active}),taskTypes=new[]{"business","delivery"}.Where(type=>CollaborationService.CanAssignTask(info,type)).ToArray(),handoffs=money?info.History.Select(h=>new{h.Name,h.Reason,h.CreatedAt}):null,scope="负责人和协作人决定该单据的访问范围；交接记录仅在有金额读取权限时返回"};

  return(JsonSerializer.Serialize(result,ContextJson),false);
 }
 internal static async Task<(string Text,bool Prepared)> QueryWorkItems(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["mine","status","page"],"kind","documentId");
  var mine=ReadBoolean(args.GetProperty("mine"),"$.mine");var status=ReadText(args.GetProperty("status"),"$.status");var page=ReadInteger(args.GetProperty("page"),"$.page");if(page is <1 or >100)throw new ToolArgumentsException("$.page",expected:"1～100 的整数页码");
  var target=ReadTarget(args);BusinessTarget? business=null;if(target is not null)business=new(target.Value.Kind,target.Value.Id);
  var result=await CollaborationService.TasksWithinAsync(db,a,audience,new(){Search="",Page=(int)page,PageSize=20},business,mine,status);
  var visible=new List<WorkItem>();var authorizationCache=new Dictionary<(string,Guid),ResourceAuthorization>();
  foreach(var item in result.Items)
  {
   // Titles and results can contain prices, so every member needs document and amount access.
   var key=(item.Kind,item.DocumentId);if(!authorizationCache.TryGetValue(key,out var authorization)){authorization=(await DocumentSubject(db,a,item.Kind,item.DocumentId)).Authorization;authorizationCache[key]=authorization;}
   if(!authorization.CanAll(audience,item.Kind+".amount.read"))continue;visible.Add(item);
   Remember(guard,item.Kind,item.DocumentId,item.Number,true);
  }
  foreach(var item in visible)guard.WorkItems[item.Id]=item.Version;

  var body=new{mine,status,page=result.Page,pageSize=result.PageSize,total=audience.Count>1?(long?)null:result.Total,hasMore=(long)result.Page*result.PageSize<result.Total,items=visible.Select(w=>new{w.Id,w.Kind,documentId=w.DocumentId,number=w.Number,title=w.Title,assigneeId=w.AssigneeId,assignee=w.AssigneeName,dueDate=w.DueDate,status=w.Status,result=w.Result,version=w.Version,endedAt=w.EndedAt}),scope="商务待办；完成或取消使用 prepare_work_item，并提交这里的 version"};
  return(JsonSerializer.Serialize(body,ContextJson),false);
 }
 internal static async Task<(string Text,bool Prepared)> QueryOrderDelivery(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"orderId");var id=ReadReference(args.GetProperty("orderId"),"$.orderId");
  var o=await SalesService.Load(db,a,id,true,includeAmounts:false);var authorization=ResourceAuthorization.For("order",o.Access);authorization.RequireAll(audience);
  Remember(guard,"order",id,o.Number,false);
  var people=await PeopleView(db,a.CompanyId,o.DeliveryUsers);
  var works=await db.DeliveryWorksAsync(a,id);foreach(var w in works)guard.DeliveryWorks[w.Id]=w.Version;

  var body=new{order=new{id,number=o.Number,version=o.Version,status=o.Status,o.OwnerId,o.OwnerName},assignedPeople=people,workItems=works.Select(w=>new{w.Id,w.Title,w.Note,w.DueDate,w.State,w.CompletionNote,w.AssigneeId,assignee=w.Assignee,version=w.Version,updatedAt=w.UpdatedAt}),scope="交付经办人决定可指派范围；查看名单不授予指派权限。完成交付待办使用 prepare_delivery_action 并提交这里的待办 id，版本由服务端核对"};
  return(JsonSerializer.Serialize(body,ContextJson),false);
 }
 internal static async Task<(string Text,bool Prepared)> QueryDocumentComments(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"kind","id");var kind=ReadText(args.GetProperty("kind"),"$.kind");if(kind is not("quotation" or "order" or "contract"))throw new ToolArgumentsException("$.kind",expected:"quotation、order 或 contract");var id=ReadReference(args.GetProperty("id"),"$.id");
  var (_,number,_,_)=await DocumentRef(db,a,kind,id);
  var comments=await DocumentCommentService.CommentsWithinAsync(db,a,audience,new(kind,id));Remember(guard,kind,id,number,true);
  foreach(var c in comments)guard.Comments[c.Id]=c.Version;

  var body=new{kind,number,items=comments.Select(c=>new{c.Id,c.AuthorId,c.Author,c.Body,c.Version,c.CreatedAt,c.UpdatedAt}),scope="评论不是审批意见；只能编辑本人评论"};
  return(JsonSerializer.Serialize(body,ContextJson),false);
 }
 // ---- preview builders (used by prepare, proposal read and batch revalidation) ----
 static async Task<AgentMaintenancePreview> SharingPreview(IWorkspace db,Actor a,AgentSharingInput input)
 {
  if(input.TargetType=="customer")
  {
   var c=await db.CustomerAsync(a.CompanyId,input.Id)??throw new RuleViolation("客户不存在。");
   return new(input.TargetType,"share",input.Id,c.Version,c.Name,Snapshot(new{owner=(await PeopleView(db,a.CompanyId,[c.OwnerId]))[0],members=await PeopleView(db,a.CompanyId,c.BusinessUsers)}),Snapshot(new{owner=(await PeopleView(db,a.CompanyId,[input.OwnerId]))[0],members=await PeopleView(db,a.CompanyId,input.Members)}));
  }
  var reference=await DocumentRef(db,a,input.TargetType,input.Id);
  return new(input.TargetType,"share",input.Id,reference.Version,reference.Number,Snapshot(new{owner=(await PeopleView(db,a.CompanyId,[reference.Access.OwnerId]))[0],members=await PeopleView(db,a.CompanyId,(reference.Access.BusinessUsers??new HashSet<Guid>()))}),Snapshot(new{owner=(await PeopleView(db,a.CompanyId,[input.OwnerId]))[0],members=await PeopleView(db,a.CompanyId,input.Members)}));
 }
 static async Task<AgentMaintenancePreview> WorkItemPreview(IWorkspace db,Actor a,AgentWorkItemInput input)
 {
  if(input.Action=="create"){var (_,number,version,_)=await DocumentRef(db,a,input.Kind,input.DocumentId);return new("workitem","create",input.DocumentId,version,(number+" · "+input.Title).Trim(),NullSnapshot,Snapshot(new{assignee=await PeopleView(db,a.CompanyId,[input.AssigneeId]),title=input.Title,dueDate=input.DueDate,status="open",input.AddMember,input.Reason}));}
  var item=await db.WorkItemAsync(a.CompanyId,input.Id)??throw new RuleViolation("待办不存在。");var (_,number2,_,_)=await DocumentRef(db,a,item.Kind,item.DocumentId);
  return new("workitem",input.Action,input.Id,input.Version,number2+" · "+item.Title,Snapshot(new{status=item.Status,result=item.Result}),Snapshot(new{status=input.Action=="complete"?"completed":"cancelled",result=input.Result}));
 }
 static async Task<AgentMaintenancePreview> DeliveryPreview(IWorkspace db,Actor a,AgentDeliveryInput input)
 {
  var o=await SalesService.Load(db,a,input.OrderId,true,includeAmounts:false);
  if(input.Action=="assign_members")return new("delivery","assign_members",input.OrderId,o.Version,o.Number,Snapshot(new{people=await PeopleView(db,a.CompanyId,o.DeliveryUsers)}),Snapshot(new{people=await PeopleView(db,a.CompanyId,input.Users)}));
  if(input.Action=="create_work")return new("delivery","create_work",input.OrderId,o.Version,o.Number,NullSnapshot,Snapshot(new{assignee=await PeopleView(db,a.CompanyId,[input.AssigneeId]),title=input.Title,note=input.Note,dueDate=input.DueDate,state="open",input.AddMember,input.Reason}));
  var work=(await db.DeliveryWorksAsync(a,input.OrderId)).SingleOrDefault(w=>w.Id==input.WorkId)??throw new RuleViolation("交付待办不存在。");
  return new("delivery","complete_work",input.OrderId,o.Version,o.Number,Snapshot(new{state=work.State,note=work.CompletionNote}),Snapshot(new{state="completed",note=input.Note}));
 }
 static async Task<AgentMaintenancePreview> CommentPreview(IWorkspace db,Actor a,AgentCommentInput input)
 {
  var (_,number,version,_)=await DocumentRef(db,a,input.Kind,input.Id);var oldBody="";
  if(input.Version>0||input.CommentId!=Guid.Empty){var old=(await db.DocumentCommentsAsync(a.CompanyId,new BusinessTarget(input.Kind,input.Id))).SingleOrDefault(c=>c.Id==input.CommentId);oldBody=old?.Body??"";}
  return new(input.Kind,"comment",input.Id,version,number,Snapshot(new{body=oldBody}),Snapshot(new{body=input.Body}));
 }
 static async Task<AgentMaintenancePreview> AttachmentPreview(IWorkspace db,Actor a,AgentAttachmentInput input)
 {
  if(input.Action is "replace" or "cleanup_replaced")
  {
   var before=await db.AttachmentAsync(a.CompanyId,input.AttachmentId)??throw new RuleViolation("附件不存在。");
   var (_,number,_,_)=await DocumentRef(db,a,before.Target.Kind,before.Target.Id);
   if(input.Action=="replace")
   {
    if(input.UploadFileId!=Guid.Empty)
    {
     var source=await db.ConversationFileMetadataAsync(a,input.UploadFileId)??throw new RuleViolation("会话文件不存在或不可访问。");
     var plan=await AttachmentService.ReplacementFilePlan(db,a,new(input.AttachmentId,input.Version,Guid.NewGuid(),input.Reason),new DocumentAttachment{FileId=source.FileId,Name=source.Name,ContentType=source.ContentType,Size=source.Size,Sha256=source.Sha256});
     return new(before.Target.Kind,"attachment_replace",before.Target.Id,input.Version,number,Snapshot(new{file=before.Name,hash=before.Sha256}),Snapshot(new{file=plan.After.Name,hash=plan.After.Sha256,reason=input.Reason}));
    }
    var replacement=await AttachmentService.ReplacementPlan(db,a,new(input.AttachmentId,input.FileId,input.Version,Guid.NewGuid(),input.Reason));
    return new(before.Target.Kind,"attachment_replace",before.Target.Id,input.Version,number,Snapshot(new{file=before.Name,hash=before.Sha256}),Snapshot(new{file=replacement.After.Name,hash=replacement.After.Sha256,reason=input.Reason}));
   }
   await AttachmentService.ReplacedCleanupPlan(db,a,new(before.Target,before.Id,input.Version,Guid.NewGuid(),input.Reason));
   return new(before.Target.Kind,"attachment_cleanup",before.Target.Id,input.Version,number,Snapshot(new{file=before.Name,hash=before.Sha256}),Snapshot(new{removed=true,reason=input.Reason}));
  }
  if(input.Action=="remove"){var f=await db.AttachmentAsync(a.CompanyId,input.AttachmentId)??throw new RuleViolation("附件不存在。");var (_,number,_,_)=await DocumentRef(db,a,f.Target.Kind,f.Target.Id);return new(f.Target.Kind,"attachment_remove",input.AttachmentId,input.Version,number,Snapshot(new{name=f.Name,category=f.Category,evidence=f.Evidence}),Snapshot(new{removed=true}));}
  var s=await ShipmentService.Load(db,a,input.ShipmentId);var file=await AttachmentService.ReceiptFile(db,a,s,input.FileId);
  return new("shipment","attachment_receipt",input.ShipmentId,input.Version,s.Number,Snapshot(new{file=file.Name,evidence=file.Evidence,status=s.Status}),Snapshot(new{file=file.Name,evidence=true,status=s.Status}));
 }
 // ---- prepares ----
 static async Task<(string Text,bool Prepared)> PrepareSharing(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"targetType","id","ownerId","members","reason");
  var targetType=ReadText(args.GetProperty("targetType"),"$.targetType");if(targetType is not("customer" or "quotation" or "order" or "contract"))throw new ToolArgumentsException("$.targetType",expected:"customer、quotation、order 或 contract");
  var id=ReadReference(args.GetProperty("id"),"$.id");var ownerId=ReadReference(args.GetProperty("ownerId"),"$.ownerId");var members=ReadIdArray(args,"members","$.members");var reason=ReadText(args.GetProperty("reason"),"$.reason");
  if(ownerId==Guid.Empty||members.Contains(ownerId))throw new RuleViolation("负责人和协作人不能重复。");
  if(!guard.People.Contains(ownerId)||members.Any(m=>!guard.People.Contains(m)))throw new ToolArgumentsException("$.ownerId",expected:"已查询的启用同事账号（search_people）",actual:"人员引用尚未查询");
  long version;
  if(targetType=="customer")
  {
   if(!guard.Customers.Contains(id))throw new ToolArgumentsException("$.id",expected:"已查询客户 id",actual:"客户引用尚未查询");
   var c=await db.CustomerAsync(executor.CompanyId,id)??throw new RuleViolation("客户不存在或不可访问。");
   ResourceAuthorization.For("customer",c.Access).RequireAll(audience);executor.Require("document.share",c.Access);if(ownerId!=c.OwnerId)ResourceAuthorization.For("customer",c.Access).Require(executor,"customer.write");version=c.Version;
  }
  else
  {
   if(!guard.Documents.Any(d=>d.Kind==targetType&&d.Id==id))throw new ToolArgumentsException("$.id",expected:"已查询的同类型单据 id",actual:"单据引用尚未查询");
   var subject=await DocumentSubject(db,executor,targetType,id);
   subject.Authorization.RequireAll(audience);
   executor.Require("document.share",subject.Access);
   if(ownerId!=subject.Access.OwnerId)executor.Require(targetType+".write",subject.Access);
   version=subject.Version;
  }
  var input=new AgentSharingInput(targetType,id,version,ownerId,members,reason);var preview=await SharingPreview(db,executor,input);
  await AddModuleProposal(db,requester,executor,conversation,running,targetType,"share",input,preview);
  return("协作变更已准备，等待确认；共享范围尚未改变。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareWorkItem(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["action"],"kind","documentId","assigneeId","title","dueDate","workItemId","result","addMember","reason");
  var action=ReadText(args.GetProperty("action"),"$.action");
  if(action=="create")
  {
   if(OptionalText(args,"kind") is not string kind||kind is not("quotation" or "order" or "contract"))throw new ToolArgumentsException("$.kind",expected:"create 时的 quotation、order 或 contract");
   if(OptionalText(args,"documentId") is not string idText||!Guid.TryParse(idText,out var documentId))throw new ToolArgumentsException("$.documentId",expected:"create 时的已查询单据 UUID");
   if(OptionalText(args,"assigneeId") is not string assigneeText||!Guid.TryParse(assigneeText,out var assigneeId))throw new ToolArgumentsException("$.assigneeId",expected:"create 时的 search_people 人员 UUID");
   var title=OptionalText(args,"title")??throw new ToolArgumentsException("$.title",expected:"create 时的待办内容");
   DateOnly? dueDate=args.TryGetProperty("dueDate",out var due)&&due.ValueKind!=JsonValueKind.Null?ReadDate(due,"$.dueDate"):null;
   if(!guard.Documents.Any(d=>d.Kind==kind&&d.Id==documentId))throw new ToolArgumentsException("$.documentId",expected:"已查询的同类型单据 id",actual:"单据引用尚未查询");
   if(!guard.People.Contains(assigneeId))throw new ToolArgumentsException("$.assigneeId",expected:"已查询的启用同事账号（search_people）",actual:"人员引用尚未查询");
   var created=await DocumentSubject(db,executor,kind,documentId);
   created.Authorization.RequireAll(audience,kind+".amount.read");
   executor.Require("workitem.assign",created.Access);
   var input=new AgentWorkItemInput("create",kind,documentId,assigneeId,title,dueDate,Guid.Empty,created.Version,""){AddMember=OptionalAddMember(args),Reason=OptionalText(args,"reason")??""};await CollaborationService.ValidateAssignmentWithinAsync(db,executor,Assignment(input,Guid.NewGuid()));await AddModuleProposal(db,requester,executor,conversation,running,"workitem","create",input,await WorkItemPreview(db,executor,input));
   return("商务待办已准备，等待确认；尚未保存。",true);
  }
  if(action is not("complete" or "cancel"))throw new ToolArgumentsException("$.action",expected:"create、complete 或 cancel");
  if(OptionalText(args,"workItemId") is not string workText||!Guid.TryParse(workText,out var workId))throw new ToolArgumentsException("$.workItemId",expected:"待办列表返回的 UUID");
  var result=OptionalText(args,"result")??throw new ToolArgumentsException("$.result",expected:action=="complete"?"处理结果":"取消原因");
  if(!guard.WorkItems.TryGetValue(workId,out var itemVersion))throw new ToolArgumentsException("$.workItemId",expected:"待办列表返回的 id",actual:"待办引用尚未查询");
  var item=await db.WorkItemAsync(executor.CompanyId,workId)??throw new RuleViolation("待办不存在或不可访问。");
  var subject=await DocumentSubject(db,executor,item.Kind,item.DocumentId);
  subject.Authorization.RequireAll(audience,item.Kind+".amount.read");
  if(action=="complete"){executor.Require("workitem.complete",subject.Access);if(item.AssigneeId!=executor.Id)throw new RuleViolation("仅执行人可以登记待办完成。");}else executor.Require("workitem.assign",subject.Access);
  var input2=new AgentWorkItemInput(action,"",Guid.Empty,item.AssigneeId,"",null,workId,itemVersion,result);await AddModuleProposal(db,requester,executor,conversation,running,"workitem",action,input2,await WorkItemPreview(db,executor,input2));
  return("待办处理已准备，等待确认；待办状态尚未改变。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareDeliveryAction(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["action","orderId"],"users","reason","assigneeId","title","note","dueDate","workId","addMember");
  var action=ReadText(args.GetProperty("action"),"$.action");var orderId=ReadReference(args.GetProperty("orderId"),"$.orderId");
  var o=await SalesService.Load(db,executor,orderId,true,includeAmounts:false);ResourceAuthorization.For("order",o.Access).RequireAll(audience);
  AgentDeliveryInput input;
  if(action=="assign_members")
  {
   executor.Require("document.share",o.Access);var users=ReadIdArray(args,"users","$.users");var reason=OptionalText(args,"reason")??throw new ToolArgumentsException("$.reason",expected:"指派说明");
   if(users.Any(u=>!guard.People.Contains(u)))throw new ToolArgumentsException("$.users",expected:"已查询的启用同事账号（search_people）",actual:"人员引用尚未查询");
   if(OptionalAddMember(args))
   {
    BusinessExecutor.State(o.Status,"draft","confirmed");
    if(users.Length==0)throw new ToolArgumentsException("$.users",expected:"至少一个拟新增的经办人");
    if(users.All(o.DeliveryUsers.Contains))return("这些人员已是该订单的交付经办人，无需变更。",false);
    users=o.DeliveryUsers.Union(users).Order().ToArray();
    if(users.Length>50)throw new RuleViolation("交付经办人最多 50 人。");
   }
   input=new(action,orderId,o.Version,users,reason,Guid.Empty,"","",null,Guid.Empty);
  }
  else if(action=="create_work")
  {
   executor.Require("deliverywork.assign",o.Access);BusinessExecutor.State(o.Status,"confirmed");
   if(OptionalText(args,"assigneeId") is not string assigneeText||!Guid.TryParse(assigneeText,out var assigneeId))throw new ToolArgumentsException("$.assigneeId",expected:"search_people 返回的交付成员 UUID");
   if(!guard.People.Contains(assigneeId))throw new ToolArgumentsException("$.assigneeId",expected:"已查询的启用同事账号（search_people）",actual:"人员引用尚未查询");
   var title=OptionalText(args,"title")??throw new ToolArgumentsException("$.title",expected:"交付事项");var note=OptionalText(args,"note")??"";DateOnly? dueDate=args.TryGetProperty("dueDate",out var due)&&due.ValueKind!=JsonValueKind.Null?ReadDate(due,"$.dueDate"):null;
   input=new(action,orderId,o.Version,[],OptionalText(args,"reason")??"",assigneeId,title,note,dueDate,Guid.Empty){AddMember=OptionalAddMember(args)};
   await CollaborationService.ValidateAssignmentWithinAsync(db,executor,Assignment(input,Guid.NewGuid()));
  }
  else if(action=="complete_work")
  {
   executor.Require("deliverywork.complete",o.Access);BusinessExecutor.State(o.Status,"confirmed");
   if(OptionalText(args,"workId") is not string workText||!Guid.TryParse(workText,out var workId))throw new ToolArgumentsException("$.workId",expected:"get_order_delivery 返回的交付待办 UUID");
   if(!guard.DeliveryWorks.ContainsKey(workId))throw new ToolArgumentsException("$.workId",expected:"get_order_delivery 返回的待办 id",actual:"待办引用尚未查询");
   var note=OptionalText(args,"note")??throw new ToolArgumentsException("$.note",expected:"处理说明");
   var work=(await db.DeliveryWorksAsync(executor,orderId)).SingleOrDefault(w=>w.Id==workId)??throw new RuleViolation("交付待办不存在。");if(work.AssigneeId!=executor.Id)throw new RuleViolation("只有当前指派人可以完成交付待办。");
   input=new(action,orderId,o.Version,[], "",Guid.Empty,"",note,null,workId);
  }
  else throw new ToolArgumentsException("$.action",expected:"assign_members、create_work 或 complete_work");
  await AddModuleProposal(db,requester,executor,conversation,running,"delivery",action,input,await DeliveryPreview(db,executor,input));
  return("交付变更已准备，等待确认；订单状态尚未改变。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareDocumentComment(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["kind","id","body"],"commentId");
  var kind=ReadText(args.GetProperty("kind"),"$.kind");if(kind is not("quotation" or "order" or "contract"))throw new ToolArgumentsException("$.kind",expected:"quotation、order 或 contract");var id=ReadReference(args.GetProperty("id"),"$.id");var body=ReadText(args.GetProperty("body"),"$.body");
  if(!guard.Documents.Any(d=>d.Kind==kind&&d.Id==id))throw new ToolArgumentsException("$.id",expected:"已查询的同类型单据 id",actual:"单据引用尚未查询");
  var subject=await DocumentSubject(db,executor,kind,id);
  subject.Authorization.RequireAll(audience,kind+".amount.read");
  DocumentCommentService.RequireWrite(executor,kind,subject.Access);
  Guid commentId;long commentVersion;
  if(OptionalText(args,"commentId") is string commentText&&Guid.TryParse(commentText,out var existing))
  {
   if(!guard.Comments.TryGetValue(existing,out commentVersion))throw new ToolArgumentsException("$.commentId",expected:"评论列表返回的 id",actual:"评论引用尚未查询");
   var old=(await db.DocumentCommentsAsync(executor.CompanyId,new BusinessTarget(kind,id))).SingleOrDefault(c=>c.Id==existing)??throw new RuleViolation("评论不存在或已删除。");if(old.AuthorId!=executor.Id)throw new RuleViolation("只能编辑本人评论；需补充变更说明时新增评论。","comment_author_mismatch");commentId=existing;
  }else{commentId=Guid.NewGuid();commentVersion=0;}
  var input=new AgentCommentInput(kind,id,commentId,commentVersion,body);await AddModuleProposal(db,requester,executor,conversation,running,kind,"comment",input,await CommentPreview(db,executor,input));
  return("评论已准备，等待确认；尚未保存。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareAttachmentAction(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["action"],"attachmentId","reason","shipmentId","fileId","uploadFileId");
  var action=ReadText(args.GetProperty("action"),"$.action");AgentAttachmentInput input;
  if(action is "replace" or "cleanup_replaced")
  {
   var oldId=ReadReference(args.GetProperty("attachmentId"),"$.attachmentId");
   if(!guard.Attachments.ContainsKey(oldId))throw new ToolArgumentsException("$.attachmentId",expected:"已查询的单据附件标识");
   var before=await AttachmentService.DownloadWithinAsync(db,executor,oldId);
   var subject=await DocumentSubject(db,executor,before.Target.Kind,before.Target.Id);
   subject.Authorization.RequireAll(audience);
   BusinessExecutor.Version(subject.Version,ObservedVersion(guard,before.Target.Kind,before.Target.Id));
   var newId=Guid.Empty;var uploadId=Guid.Empty;var uploadHash="";
   if(action=="replace")
   {
    var existing=OptionalText(args,"fileId");var upload=OptionalText(args,"uploadFileId");
    if((existing is null)==(upload is null))throw new ToolArgumentsException("$.uploadFileId",expected:"fileId 或 uploadFileId 二选一：已关联的新附件或当前会话中的新文件");
    if(existing is not null){newId=ReadReference(args.GetProperty("fileId"),"$.fileId");if(!guard.Attachments.ContainsKey(newId))throw new ToolArgumentsException("$.fileId",expected:"已查询或同组前项已关联的新附件标识");}
    else
    {
     if(!Guid.TryParse(upload,out uploadId))throw new ToolArgumentsException("$.uploadFileId",expected:"当前会话文件清单中的 UUID");
     if(!guard.Files.Contains(uploadId))throw new ToolArgumentsException("$.uploadFileId",expected:"当前会话文件清单中的新文件 id",actual:"文件引用尚未查询");
     var source=await ConversationDocumentAccess.ReadAsync(db,executor,conversation,uploadId,audience.Select(v=>v.Id).ToArray(),data:false);
     uploadHash=source.Sha256;
    }
   }
   foreach(var viewer in audience){await AttachmentService.DownloadWithinAsync(db,viewer,oldId);if(action=="replace"&&newId!=Guid.Empty)await AttachmentService.DownloadWithinAsync(db,viewer,newId);}
   input=new(action,oldId,subject.Version,OptionalText(args,"reason")??"",Guid.Empty,newId){UploadFileId=uploadId,UploadSha256=uploadHash,ConversationId=conversation};
   var preview=await AttachmentPreview(db,executor,input);
   await AddModuleProposal(db,requester,executor,conversation,running,before.Target.Kind,action=="replace"?"attachment_replace":"attachment_cleanup",input,preview);
   return("附件操作已准备，等待确认。",true);
  }
  if(action=="remove")
  {
   if(OptionalText(args,"attachmentId") is not string fileText||!Guid.TryParse(fileText,out var attachmentId))throw new ToolArgumentsException("$.attachmentId",expected:"单据详情附件清单返回的 UUID");
   var reason=OptionalText(args,"reason")??throw new ToolArgumentsException("$.reason",expected:"移除原因");
   var f=await db.AttachmentAsync(executor.CompanyId,attachmentId)??throw new RuleViolation("附件不存在或不可访问。");
   var kind=f.Target.Kind;var subject=await DocumentSubject(db,executor,kind,f.Target.Id);
   subject.Authorization.RequireAll(audience);
   executor.Require(kind+".attachment.read",subject.Access);
   if(kind=="shipment"&&f.ContainsPrices&&!subject.Authorization.Can(executor,"order.amount.read"))throw new RuleViolation("附件不存在或不可访问。");
   input=new("remove",attachmentId,subject.Version,reason,Guid.Empty,Guid.Empty);
  }
  else if(action=="link_receipt")
  {
   if(OptionalText(args,"shipmentId") is not string shipmentText||!Guid.TryParse(shipmentText,out var shipmentId))throw new ToolArgumentsException("$.shipmentId",expected:"已查询发货单 UUID");
   if(OptionalText(args,"fileId") is not string receiptText||!Guid.TryParse(receiptText,out var fileId))throw new ToolArgumentsException("$.fileId",expected:"发货详情附件清单中未移除的签字回单 UUID");
   if(!guard.Documents.Any(d=>d.Kind=="shipment"&&d.Id==shipmentId))throw new ToolArgumentsException("$.shipmentId",expected:"已查询的 shipment 单据 id",actual:"单据引用尚未查询");
   if(!guard.Attachments.ContainsKey(fileId))throw new ToolArgumentsException("$.fileId",expected:"发货详情附件清单中已保存的签字回单 UUID、同一组合内附件步骤的 {\"$ref\":\"步骤key.id\"}，或本会话已确认附件步骤返回的附件 id；单独待确认的上传不是单据附件。只登记签收时省略本工具，用 prepare_business_action 的 receive 填 date/note；确需回单时在同一组合先准备附件步骤再引用，或先确认上传后用本工具关联",actual:"附件引用尚未查询或尚未保存为单据附件");
   var s=await ShipmentService.Load(db,executor,shipmentId);var authorization=ResourceAuthorization.For(s);
   authorization.RequireAll(audience);
   authorization.Require(executor,"shipment.receive");
   await AttachmentService.ReceiptFile(db,executor,s,fileId);input=new("link_receipt",Guid.Empty,s.Version,"",shipmentId,fileId);
  }
  else throw new ToolArgumentsException("$.action",expected:"remove、link_receipt、replace 或 cleanup_replaced");
  await AddModuleProposal(db,requester,executor,conversation,running,input.Action=="remove"?(await db.AttachmentAsync(executor.CompanyId,input.AttachmentId))!.Target.Kind:"shipment",input.Action=="remove"?"attachment_remove":"attachment_receipt",input,await AttachmentPreview(db,executor,input));
  return(input.Action=="remove"?"附件移除已准备，等待确认；原件尚未移除。":"签收回单证据关联已准备，等待确认；尚未登记。",true);
 }
 // ---- confirmations ----
 static async Task<Guid> ConfirmSharing(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentSharingInput>(p.PayloadJson)!;
  if(input.TargetType=="customer")await WorkspaceService.SaveCollaborationWithinAsync(db,a,new CollaborationChange{CustomerId=input.Id,Version=input.Version,OwnerId=input.OwnerId,Collaborators=[..input.Members],Reason=input.Reason});
  else await BusinessAgentCommands.ShareDocument.Execute(db,a,new DocumentSharing(new(input.TargetType,input.Id),input.Version,p.Id,input.OwnerId,input.Members,input.Reason));
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",input.Id);return input.Id;
 }
 static bool OptionalAddMember(JsonElement args)=>args.TryGetProperty("addMember",out var value)&&value.ValueKind!=JsonValueKind.Null&&ReadBoolean(value,"$.addMember");
 static CollaborationTaskAssignment Assignment(AgentWorkItemInput input,Guid key)=>new(new(input.Kind,input.DocumentId),input.Version,key,"business",input.AssigneeId,input.Title,input.DueDate,input.AddMember,input.Reason);
 static CollaborationTaskAssignment Assignment(AgentDeliveryInput input,Guid key)=>new(new("order",input.OrderId),input.Version,key,"delivery",input.AssigneeId,input.Title,input.DueDate,input.AddMember,input.Reason,input.Note);
 static async Task<Guid> ConfirmWorkItem(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentWorkItemInput>(p.PayloadJson)!;Guid id;
  if(input.Action=="create")id=await CollaborationService.AssignTaskWithinAsync(db,a,Assignment(input,p.Id));
  else id=await BusinessAgentCommands.ActWorkItem.Execute(db,a,new WorkItemAction(input.Id,input.Version,p.Id,input.Action,input.Result));
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 static async Task<Guid> ConfirmDeliveryAction(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentDeliveryInput>(p.PayloadJson)!;Guid id;
  if(input.Action=="assign_members")id=await BusinessAgentCommands.AssignDeliveryMembers.Execute(db,a,new DeliveryAssignment(input.OrderId,input.Version,p.Id,input.Users,input.Reason));
  else if(input.Action=="create_work")id=await CollaborationService.AssignTaskWithinAsync(db,a,Assignment(input,p.Id));
  else id=await DeliveryWorkService.CompleteWithinAsync(db,a,input.OrderId,input.WorkId,input.Version,p.Id,input.Note);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 static async Task<Guid> ConfirmDocumentComment(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentCommentInput>(p.PayloadJson)!;var id=await BusinessAgentCommands.SaveDocumentComment.Execute(db,a,new CommentInput(new(input.Kind,input.Id),input.CommentId,input.Version,p.Id,input.Body));
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 static async Task<Guid> ConfirmAttachmentAction(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentAttachmentInput>(p.PayloadJson)!;Guid id;
  if(input.Action=="replace"&&input.UploadFileId!=Guid.Empty)
 {
  var source=await ConversationDocumentAccess.ReadAsync(db,a,p.ConversationId,input.UploadFileId,[],data:true);
  if(source.Sha256!=input.UploadSha256)throw new RuleViolation("会话文件已变化，请重新准备。","document_integrity_failed");
  id=await AttachmentService.ReplaceWithFileWithinAsync(db,a,new(input.AttachmentId,input.Version,p.Id,input.Reason),new DocumentAttachment{FileId=source.FileId,Name=source.Name,Data=source.Data,ContentType=source.ContentType,Size=source.Size,Sha256=source.Sha256});
 }
 else if(input.Action=="replace")id=await AttachmentService.ReplaceWithinAsync(db,a,new(input.AttachmentId,input.FileId,input.Version,p.Id,input.Reason));
  else if(input.Action=="cleanup_replaced"){var f=await db.AttachmentAsync(a.CompanyId,input.AttachmentId)??throw new RuleViolation("附件不存在。");id=await AttachmentService.CleanupReplacedWithinAsync(db,a,new(f.Target,f.Id,input.Version,p.Id,input.Reason));}
  else if(input.Action=="remove")id=await AttachmentService.RemoveWithinAsync(db,a,new AttachmentRemoval(input.AttachmentId,input.Version,p.Id,input.Reason));
  else id=await BusinessAgentCommands.LinkShipmentReceipt.Execute(db,a,new ReceiptAttachment(input.ShipmentId,input.Version,p.Id,input.FileId));
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 // ---- proposal reads ----
 static async Task ReadSharing(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentSharingInput>(p.PayloadJson)!;
  if(input.TargetType=="customer"){var c=await db.CustomerAsync(a.CompanyId,input.Id)??throw new RuleViolation("客户不存在。");ResourceAuthorization.For("customer",c.Access).Require(a);return;}
  (await DocumentSubject(db,a,input.TargetType,input.Id)).Authorization.Require(a);
 }
 static async Task ReadWorkItem(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentWorkItemInput>(p.PayloadJson)!;
  if(input.Action=="create"){(await DocumentSubject(db,a,input.Kind,input.DocumentId)).Authorization.Require(a,input.Kind+".amount.read");return;}
  var item=await db.WorkItemAsync(a.CompanyId,input.Id)??throw new RuleViolation("待办不存在。");(await DocumentSubject(db,a,item.Kind,item.DocumentId)).Authorization.Require(a,item.Kind+".amount.read");
 }
 static async Task ReadDeliveryAction(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentDeliveryInput>(p.PayloadJson)!;var o=await SalesService.Load(db,a,input.OrderId,true,includeAmounts:false);ResourceAuthorization.For("order",o.Access).Require(a);
 }
 static async Task ReadDocumentComment(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentCommentInput>(p.PayloadJson)!;(await DocumentSubject(db,a,input.Kind,input.Id)).Authorization.Require(a,input.Kind+".amount.read");
 }
 static async Task ReadAttachmentAction(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentAttachmentInput>(p.PayloadJson)!;
  if(input.Action is "remove" or "replace" or "cleanup_replaced"){await AttachmentService.HistoryAvailableWithinAsync(db,a,input.AttachmentId);if(input.Action=="replace"){if(input.UploadFileId!=Guid.Empty)await ConversationDocumentAccess.ReadAsync(db,a,p.ConversationId,input.UploadFileId,[],data:false);else await AttachmentService.HistoryAvailableWithinAsync(db,a,input.FileId);}return;}

  var s=await ShipmentService.Load(db,a,input.ShipmentId);ResourceAuthorization.For(s).Require(a);
 }
}
