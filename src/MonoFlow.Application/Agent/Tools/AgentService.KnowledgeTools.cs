using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
// Knowledge scope, versions, processing actions and OCR correction. Everything stays owner-scoped and
// previewed; correction only ever replaces page text and keeps the original OCR evidence.
public sealed record AgentKnowledgeScopeInput(Guid DocumentId,long Version,string Scope,Guid[] Products);
public sealed record AgentKnowledgeVersionInput(Guid DocumentId,long Version,Guid FileId,string Title,string Sha256);
public sealed record AgentKnowledgeActionInput(Guid DocumentId,long Version,string Action,string Reason);
public sealed record AgentCorrectionEdit(int Index,string Text);
public sealed record AgentCorrectionInput(Guid DocumentId,string Action,long Revision,string Reason,AgentCorrectionEdit[] Edits,Guid SourceVersionId=default);
public sealed partial class AgentService
{
 const int CorrectionPageSize=5;
 static void AddKnowledgeLifecycleTools(Actor a,List<AgentTool> tools)
 {
  if(a.Has("knowledge.view")&&a.Has("knowledge.write")){
   tools.Add(new("prepare_knowledge_scope","用于准备资料适用范围变更；不修改正文、版本或可见范围。general 表示适用于全部型号，unassigned 表示待归类，products 需要 1～20 个已查询型号并完整替换现有关联。通用资料无需逐型号关联；单个型号的快速关联仍可使用 prepare_product_document_link，但批量、通用或待归类必须使用本工具。关联不扩大资料可见权限，仍须核对原文适用对象。只有资料所有者可维护。可见性和客户发布用 prepare_knowledge_access。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"documentId":{"type":"string","format":"uuid"},"scope":{"type":"string","enum":["general","unassigned","products"]},"products":{"type":"array","maxItems":20,"uniqueItems":true,"items":{"type":"string","format":"uuid"},"description":"scope=products 时 1～20 个已查询型号；其他情况填 []"}},"required":["documentId","scope","products"]}""")));
   tools.Add(new("prepare_knowledge_version","用于准备为已有资料上传新版本；不删除原件和历史版本，不改变适用范围。documentId 来自资料清单，fileId 来自当前会话文件；标题省略沿用当前标题。新版本会排队提取和索引，完成前检索继续使用旧有效版本；客户发布仍需另行发布。只有资料所有者可上传，文件类型和大小按资料库限制校验。新版本可见性沿用资料设置。新建资料用 prepare_product_document；可见性用 prepare_knowledge_access；移除或重试用 prepare_knowledge_action。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"documentId":{"type":"string","format":"uuid"},"fileId":{"type":"string","format":"uuid","description":"list_conversation_files 返回的会话文件 id"},"title":{"type":["string","null"],"maxLength":180,"description":"省略沿用当前标题"}},"required":["documentId","fileId"]}""")));
   tools.Add(new("prepare_knowledge_action","用于准备资料移除、重新提取、重建索引或取消处理；不立即删除原件。remove 必须填写移除原因，移除后所有版本停止访问，原件按留存规则保留；retry 仅用于提取失败，index_retry 仅用于索引失败，cancel 用于取消排队或处理中任务。动作是否可用取决于当前状态。只有资料所有者可维护，remove 还需要知识移除权限。提交后按资料版本重新校验；移除不等于物理删除。可见性和客户发布用 prepare_knowledge_access；批量删除用 prepare_record_deletion。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"documentId":{"type":"string","format":"uuid"},"action":{"type":"string","enum":["remove","retry","index_retry","cancel"]},"reason":{"type":["string","null"],"maxLength":500,"description":"remove 时必填的移除原因"}},"required":["documentId","action"]}""")));
   tools.Add(new("prepare_knowledge_correction","用于准备保存 OCR 校对或提交为新版本；不直接改变检索内容。save 只提交要更正的段索引和新正文，系统保留原段位置、上下文和 OCR 证据，reason 必填；submit 使用校对页返回的 revision，生成新的可检索版本并重新索引。只允许校对原段正文，不能改段数、位置或证据；已提交的校对不能重复提交。只有资料所有者可操作。提交后按来源版本和校对修订号重新校验。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"documentId":{"type":"string","format":"uuid"},"action":{"type":"string","enum":["save","submit"]},"reason":{"type":["string","null"],"maxLength":1000,"description":"save 时的校对原因"},"edits":{"type":["array","null"],"maxItems":100,"items":{"type":"object","additionalProperties":false,"properties":{"index":{"type":"integer","minimum":0},"text":{"type":"string","minLength":1,"maxLength":200000}},"required":["index","text"]},"description":"save 时要更正的段索引和新正文"},"revision":{"type":["integer","null"],"minimum":0,"description":"submit 时保存后的校对修订号"}},"required":["documentId","action"]}""")));
  }
 }
 internal static async Task<(string Text,bool Prepared)> QueryKnowledgeDocument(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"documentId");var id=ReadReference(args.GetProperty("documentId"),"$.documentId");foreach(var viewer in audience)await KnowledgeService.Readable(db,viewer,id);
  var (document,versions)=await KnowledgeService.DetailWithinAsync(db,a,id);
  guard.KnowledgeDocuments.Add(document.Id);guard.MasterEdits["knowledge/"+document.Id]=document.Version;

  var body=new{document=new{id=document.Id,title=document.Title,filename=document.Filename,version=document.Version,scopeKind=document.ScopeKind,visibility=document.Visibility,latestVersionId=document.LatestVersionId,activeVersionId=document.ActiveVersionId,publishedVersionId=document.PublishedVersionId,publishedRevision=document.PublishedRevision,canMaintain=document.OwnerId==a.Id&&a.Has("knowledge.write")},products=audience.CanAll("product.view")?document.Products:null,versions=versions.Select(v=>new{v.Id,v.Revision,v.Name,v.Status,v.IndexStatus,v.Size,v.Sha256,v.CreatedAt,published=document.PublishedVersionId==v.Id}),scope="元数据与版本；正文结论使用 search_knowledge，校对内容使用 get_knowledge_correction"};
  return(JsonSerializer.Serialize(body,ContextJson),false);
 }
 internal static async Task<(string Text,bool Prepared)> QueryKnowledgeCorrection(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["documentId"],"page");var id=ReadReference(args.GetProperty("documentId"),"$.documentId");foreach(var viewer in audience)await KnowledgeService.Readable(db,viewer,id);
  var command=args.TryGetProperty("page",out var pageNode)&&pageNode.ValueKind!=JsonValueKind.Null?ReadInteger(pageNode,"$.page"):1;if(command is <1 or >1000)throw new ToolArgumentsException("$.page",expected:"1～1000 的整数页码");
  var correction=await KnowledgeCorrectionService.PageWithinAsync(db,a,id);var sections=correction.Sections;
  guard.KnowledgeDocuments.Add(id);

  var total=(sections.Count+CorrectionPageSize-1)/CorrectionPageSize;if(total==0)total=1;var page=Math.Min((int)command,total);
  var items=sections.Skip((page-1)*CorrectionPageSize).Take(CorrectionPageSize).Select((s,offset)=>new{index=(page-1)*CorrectionPageSize+offset,location=s.Location,context=s.Context,ocr=s.Ocr,text=s.Text,chars=s.Text.Length});
  var body=new{documentId=id,revision=correction.Revision,sourceVersionId=correction.SourceVersionId,totalSections=sections.Count,page,pageSize=CorrectionPageSize,totalPages=total,submitted=correction.SubmittedVersionId is not null,items,scope="只允许替换正文；来源位置、上下文和 OCR 证据不可修改"};
  return(JsonSerializer.Serialize(body,ContextJson),false);
 }
 // ---- preview builders ----
 static async Task<AgentMaintenancePreview> KnowledgeScopePreview(IWorkspace db,Actor a,AgentKnowledgeScopeInput input)
 {
  var d=await KnowledgeService.Readable(db,a,input.DocumentId);var before=d.Products.Select(p=>p.Id).OrderBy(v=>v).ToArray();
  return new("knowledge","scope",d.Id,d.Version,d.Title,Snapshot(new{scope=d.ScopeKind,products=before}),Snapshot(new{scope=input.Scope,products=input.Products.OrderBy(v=>v).ToArray()}));
 }
 static async Task<AgentMaintenancePreview> KnowledgeVersionPreview(IWorkspace db,Actor a,AgentKnowledgeVersionInput input)
 {
  var d=await KnowledgeService.Readable(db,a,input.DocumentId,true);var file=(await db.ConversationFileMetadataAsync(a,input.FileId))??throw new RuleViolation("会话文件不存在或不可访问。");
  return new("knowledge","version",d.Id,d.Version,input.Title.Length>0?input.Title:d.Title,Snapshot(new{latestVersionId=d.LatestVersionId,revision=d.Revision}),Snapshot(new{file=file.Name,size=file.Size,sha256=file.Sha256,status="queued"}));
 }
 static async Task<AgentMaintenancePreview> KnowledgeActionPreview(IWorkspace db,Actor a,AgentKnowledgeActionInput input)
 {
  var d=await KnowledgeService.Readable(db,a,input.DocumentId,true);
  return new("knowledge",input.Action,d.Id,d.Version,d.Title,Snapshot(new{status=d.Status,indexStatus=d.IndexStatus}),Snapshot(new{action=MapKnowledgeAction(input.Action),reason=input.Reason}));
 }
 static string MapKnowledgeAction(string action)=>action=="index_retry"?"index-retry":action;
 static async Task<AgentMaintenancePreview> KnowledgeCorrectionPreview(IWorkspace db,Actor a,AgentCorrectionInput input)
 {
  var correction=await KnowledgeCorrectionService.PageWithinAsync(db,a,input.DocumentId);var sections=correction.Sections;
  if(input.Action=="submit")return new("knowledge","correction_submit",input.DocumentId,correction.Revision,"提交校对",Snapshot(new{revision=correction.Revision}),Snapshot(new{submitted=true}));
  var before=new List<object>();var after=new List<object>();
  foreach(var edit in input.Edits){if(edit.Index<0||edit.Index>=sections.Count)throw new ToolArgumentsException("$.edits",expected:"get_knowledge_correction 返回的段索引",actual:edit.Index.ToString());var old=sections[edit.Index].Text;before.Add(new{index=edit.Index,text=Excerpt(old)});after.Add(new{index=edit.Index,text=Excerpt(edit.Text)});}
  return new("knowledge","correction_save",input.DocumentId,correction.Revision,"校对保存",Snapshot(before.ToArray()),Snapshot(after.ToArray()));
 }
 static string Excerpt(string text)=>text.Length<=200?text:text[..200]+"…";
 static IReadOnlyList<KnowledgeSection> CorrectedSections(IReadOnlyList<KnowledgeSection> original,AgentCorrectionEdit[] edits)
 {
  var texts=original.Select(s=>s.Text).ToArray();
  foreach(var edit in edits){if(edit.Index<0||edit.Index>=original.Count)throw new ToolArgumentsException("$.edits",expected:"get_knowledge_correction 返回的段索引",actual:edit.Index.ToString());if(string.IsNullOrWhiteSpace(edit.Text)||edit.Text.Length>200000)throw new RuleViolation("校对正文不能为空且不能超过 200000 字。");texts[edit.Index]=edit.Text;}
  return original.Select((s,index)=>new KnowledgeSection(s.Location,texts[index],s.Context,s.Ocr)).ToArray();
 }
 // ---- prepares ----
 static async Task<(string Text,bool Prepared)> PrepareKnowledgeScope(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"documentId","scope","products");
  var id=ReadReference(args.GetProperty("documentId"),"$.documentId");var scope=ReadText(args.GetProperty("scope"),"$.scope");if(scope is not("general" or "unassigned" or "products"))throw new ToolArgumentsException("$.scope",expected:"general、unassigned 或 products");
  var products=ReadIdArray(args,"products","$.products");
  if(!guard.KnowledgeDocuments.Contains(id))throw new ToolArgumentsException("$.documentId",expected:"list_knowledge_documents 返回的资料 id",actual:"资料引用尚未查询");
  if(scope=="products"&&(products.Length is <1 or >20))throw new RuleViolation("products 需要 1～20 个已查询型号。");
  if(products.Any(p=>!guard.Products.Contains(p)))throw new ToolArgumentsException("$.products",expected:"已查询型号 id",actual:"型号引用尚未查询");
  audience.RequireAll("knowledge.view");if(products.Length>0)audience.RequireAll("product.view");
  var d=await KnowledgeService.Readable(db,executor,id,true);
  var input=new AgentKnowledgeScopeInput(id,d.Version,scope,products);
  await AddModuleProposal(db,requester,executor,conversation,running,"knowledge","scope",input,await KnowledgeScopePreview(db,executor,input));
  return("资料适用范围变更已准备，等待确认；尚未保存。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareKnowledgeVersion(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["documentId","fileId"],"title");
  var id=ReadReference(args.GetProperty("documentId"),"$.documentId");var fileId=ReadReference(args.GetProperty("fileId"),"$.fileId");
  if(!guard.KnowledgeDocuments.Contains(id))throw new ToolArgumentsException("$.documentId",expected:"list_knowledge_documents 返回的资料 id",actual:"资料引用尚未查询");
  if(!guard.Files.Contains(fileId))throw new ToolArgumentsException("$.fileId",expected:"list_conversation_files 返回的会话文件 id",actual:"文件引用尚未查询");
  audience.RequireAll("knowledge.view");
  var d=await KnowledgeService.Readable(db,executor,id,true);
  var file=await ConversationDocumentAccess.ReadAsync(db,executor,conversation,fileId,[]);
  KnowledgeService.Validate(file.Name,file.Data);
  var title=(OptionalText(args,"title")??string.Empty).Trim();if(title.Length==0)title=d.Title;
  var input=new AgentKnowledgeVersionInput(id,d.Version,fileId,title,file.Sha256);
  await AddModuleProposal(db,requester,executor,conversation,running,"knowledge","version",input,await KnowledgeVersionPreview(db,executor,input));
  return("资料新版本已准备，等待确认；尚未上传。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareKnowledgeAction(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["documentId","action"],"reason");
  var id=ReadReference(args.GetProperty("documentId"),"$.documentId");var action=ReadText(args.GetProperty("action"),"$.action");if(action is not("remove" or "retry" or "index_retry" or "cancel"))throw new ToolArgumentsException("$.action",expected:"remove、retry、index_retry 或 cancel");
  if(!guard.KnowledgeDocuments.Contains(id))throw new ToolArgumentsException("$.documentId",expected:"list_knowledge_documents 返回的资料 id",actual:"资料引用尚未查询");
  audience.RequireAll("knowledge.view");
  var d=await KnowledgeService.Readable(db,executor,id,true);
  var input=new AgentKnowledgeActionInput(id,d.Version,action,OptionalText(args,"reason")??"");
  await AddModuleProposal(db,requester,executor,conversation,running,"knowledge",action,input,await KnowledgeActionPreview(db,executor,input));
  return("资料处理动作已准备，等待确认；尚未执行。",true);
 }
 static async Task<(string Text,bool Prepared)> PrepareKnowledgeCorrection(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["documentId","action"],"reason","edits","revision");
  var id=ReadReference(args.GetProperty("documentId"),"$.documentId");var action=ReadText(args.GetProperty("action"),"$.action");if(action is not("save" or "submit"))throw new ToolArgumentsException("$.action",expected:"save 或 submit");
  if(!guard.KnowledgeDocuments.Contains(id))throw new ToolArgumentsException("$.documentId",expected:"list_knowledge_documents 返回的资料 id",actual:"资料引用尚未查询");
  audience.RequireAll("knowledge.view");
  var correction=await KnowledgeCorrectionService.PageWithinAsync(db,executor,id);
  if(correction.SubmittedVersionId is not null)throw new RuleViolation("该校对已提交，请基于最新版本继续校对。");
  AgentCorrectionEdit[] edits=[];long revision=correction.Revision;var reason=OptionalText(args,"reason")??"";
  if(action=="save")
  {
   if(reason.Trim().Length==0)throw new ToolArgumentsException("$.reason",expected:"save 时的校对原因");
   if(!args.TryGetProperty("edits",out var editNode)||editNode.ValueKind!=JsonValueKind.Array)throw new ToolArgumentsException("$.edits",expected:"{index,text} 数组");
   var parsed=new List<AgentCorrectionEdit>();var index=0;
   foreach(var item in editNode.EnumerateArray()){var path=$"$.edits[{index++}]";CheckObject(item,"index","text");parsed.Add(new((int)ReadInteger(item.GetProperty("index"),path+".index"),ReadText(item.GetProperty("text"),path+".text")));}
   if(parsed.Count is <1 or >100||parsed.Select(e=>e.Index).Distinct().Count()!=parsed.Count)throw new RuleViolation("请提交 1～100 条不重复的段索引。");
   var corrected=CorrectedSections(correction.Sections,parsed.ToArray());if(corrected.Sum(s=>s.Text.Length)>2000000)throw new RuleViolation("校对后正文过长。");
   edits=parsed.ToArray();
  }
  else
  {
   if(!args.TryGetProperty("revision",out var revisionNode)||revisionNode.ValueKind==JsonValueKind.Null)throw new ToolArgumentsException("$.revision",expected:"submit 时保存后的校对修订号");
   revision=ReadInteger(revisionNode,"$.revision");if(revision!=correction.Revision)throw new RuleViolation("校对修订号已变化，请重新读取并保存。","version_conflict");
  }
  var input=new AgentCorrectionInput(id,action,revision,reason,edits,correction.SourceVersionId);
  await AddModuleProposal(db,requester,executor,conversation,running,"knowledge",action=="save"?"correction_save":"correction_submit",input,await KnowledgeCorrectionPreview(db,executor,input));
  return(action=="save"?"校对保存已准备，等待确认；尚未保存。":"校对提交已准备，等待确认；尚未生成新版本。",true);
 }
 // ---- confirmations ----
 static async Task<Guid> ConfirmKnowledgeScope(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentKnowledgeScopeInput>(p.PayloadJson)!;var id=await BusinessAgentCommands.SetKnowledgeScope.Execute(db,a,new(input.DocumentId,input.Version,p.Id,input.Scope,input.Products));
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 static async Task<Guid> ConfirmKnowledgeVersion(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentKnowledgeVersionInput>(p.PayloadJson)!;
  var file=await ConversationDocumentAccess.ReadAsync(db,a,p.ConversationId,input.FileId,[]);if(file.Sha256!=input.Sha256)throw new RuleViolation("会话文件已变化，请重新准备。","document_integrity_failed");
  var id=await KnowledgeService.SaveUploadWithinAsync(db,a,new(input.DocumentId,input.Version,p.Id,input.Title),new(){Id=Guid.NewGuid(),Name=file.Name,Data=file.Data,OriginJson=file.OriginJson});
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,input.Title);return id;
 }
 static async Task<Guid> ConfirmKnowledgeAction(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentKnowledgeActionInput>(p.PayloadJson)!;var id=await KnowledgeService.ActWithinAsync(db,a,new(input.DocumentId,input.Version,p.Id,input.Reason),MapKnowledgeAction(input.Action));
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 static async Task<Guid> ConfirmKnowledgeCorrection(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentCorrectionInput>(p.PayloadJson)!;Guid id;
  var correction=await KnowledgeCorrectionService.PageWithinAsync(db,a,input.DocumentId);
  if(input.SourceVersionId==Guid.Empty||input.SourceVersionId!=correction.SourceVersionId)throw new RuleViolation("资料原件已变化或提案未绑定原件版本，请重新准备校对提案。","version_conflict");
  BusinessExecutor.Version(correction.Revision,input.Revision);
  if(input.Action=="submit")id=await KnowledgeCorrectionService.SubmitWithinAsync(db,a,input.DocumentId,input.Revision,p.Id);
  else{var sections=CorrectedSections(correction.Sections,input.Edits);id=await BusinessAgentCommands.SaveKnowledgeCorrection.Execute(db,a,new CorrectKnowledge(input.DocumentId,input.SourceVersionId,input.Revision,p.Id,input.Reason,sections));}
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 // ---- proposal reads ----
 static async Task ReadKnowledgeScope(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentKnowledgeScopeInput>(p.PayloadJson)!;a.Require("knowledge.view");await KnowledgeService.Readable(db,a,input.DocumentId);
 }
 static async Task ReadKnowledgeVersion(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentKnowledgeVersionInput>(p.PayloadJson)!;a.Require("knowledge.view");await KnowledgeService.Readable(db,a,input.DocumentId);
 }
 static async Task ReadKnowledgeAction(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentKnowledgeActionInput>(p.PayloadJson)!;a.Require("knowledge.view");await KnowledgeService.Readable(db,a,input.DocumentId);
 }
 static async Task ReadKnowledgeCorrection(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentCorrectionInput>(p.PayloadJson)!;a.Require("knowledge.view");await KnowledgeService.Readable(db,a,input.DocumentId);
 }
}
