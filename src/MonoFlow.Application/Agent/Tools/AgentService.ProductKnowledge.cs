using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record AgentKnowledgeLinkInput(Guid ProductId,Guid DocumentId,long Version,bool Link);
public sealed partial class AgentService
{
 static void AddProductKnowledgeTools(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("knowledge.view"))return;
  tools.Add(new("list_knowledge_documents","浏览当前授权资料库元数据和版本；空 search 浏览最近资料。productId 为已查询型号时返回该型号已关联资料；通用资料仍由 search_knowledge 一起检索。查找准备关联的文档时省略 productId，避免只搜索已关联清单。元数据查询不等于读取正文，正文结论仍需 search_knowledge 核对原文。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"search":{"type":"string","maxLength":100},"page":{"type":"integer","minimum":1,"maximum":100},"productId":{"type":["string","null"],"format":"uuid","description":"可选型号筛选；浏览可见资料时省略或填 JSON null，不填空字符串。限定型号时使用已查询产品的 UUID。"}},"required":["search","page"]}""")));
  if(a.Has("knowledge.write")&&a.Has("product.view"))tools.Add(new("prepare_product_document_link","准备型号与资料的关联或解除关联提案。productId 来自已查询型号，documentId 来自 list_knowledge_documents。关联仅改变检索适用范围，不修改文档正文；解除最后一个关联后成为未关联资料。通用资料已适用全部型号，无需关联。只有资料所有者可维护，提交后保存。按用户明确要求维护关联时，不要求正文提取或索引已完成。批量、通用或待归类适用范围使用 prepare_knowledge_scope。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"productId":{"type":"string","format":"uuid"},"documentId":{"type":"string","format":"uuid"},"link":{"type":"boolean"}},"required":["productId","documentId","link"]}""")));
 }
 static async Task<(string Text,bool Prepared)> ListKnowledgeDocuments(IWorkspace db,Actor requester,IReadOnlyList<Actor> audience,Guid conversation,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["search","page"],"productId");audience.RequireAll("knowledge.view");var requestedPage=ReadInteger(args.GetProperty("page"),"$.page");if(requestedPage is <1 or >1000000)throw new ToolArgumentsException("$.page",expected:"1～1000000 的整数页码");var q=new ListQuery{Search=ReadText(args.GetProperty("search"),"$.search"),Page=(int)requestedPage,PageSize=20};q.Validate();var product=OptionalReference(args,"productId");if(product.HasValue){if(!guard.Products.Contains(product.Value))throw new RuleViolation("请先查询型号。");audience.RequireAll("product.view");}
  var page=product.HasValue?await db.ProductKnowledgePageAsync(requester,product.Value,q,"linked"):await db.KnowledgePageAsync(requester,q);var visible=new List<KnowledgeDocument>();
  foreach(var item in page.Items){if(audience.All(v=>KnowledgeAccess.CanReadDocument(v,item))){var full=await KnowledgeService.VisibleDocumentWithinAsync(db,audience.FirstOrDefault(v=>v.IsCustomer)??requester,item.Id);visible.Add(full);guard.KnowledgeDocuments.Add(item.Id);guard.MasterEdits["knowledge/"+item.Id]=item.Version;}}
  await db.UpdateAgentGuardAsync(requester,conversation,guard);
  return(JsonSerializer.Serialize(new{total=audience.Count>1?(long?)null:page.Total,page.Page,page.PageSize,guidance=product.HasValue?"这是已关联清单；查询待关联文档应使用 productId=null。正文提取或索引状态不阻止资料所有者维护关联。":"这是当前可见资料清单；可按真实标识准备关联。正文提取或索引状态不阻止资料所有者维护关联。单份资料的版本、校对和处理动作使用 get_knowledge_document、get_knowledge_correction 和 prepare_knowledge_action。",items=visible.Select(d=>new{d.Id,d.Title,d.Filename,d.Version,d.Revision,d.Status,d.IndexStatus,d.ScopeKind,d.Visibility,d.LatestVersionId,d.ActiveVersionId,d.PublishedVersionId,d.PublishedRevision,products=audience.CanAll("product.view")?d.Products:null,canMaintain=d.OwnerId==requester.Id&&requester.Has("knowledge.write")})},ContextJson),false);
 }
 static async Task<AgentMaintenancePreview> KnowledgeLinkPreview(IWorkspace db,Actor a,AgentKnowledgeLinkInput input,bool write=true)
 {
  a.Require("product.view");var product=await db.ProductAsync(a.CompanyId,input.ProductId,false)??throw new RuleViolation("型号不存在。");var d=await KnowledgeService.Readable(db,a,input.DocumentId,write);BusinessExecutor.Version(d.Version,input.Version);if(d.ScopeKind=="general")throw new RuleViolation("通用资料已适用于所有型号，无需单独关联。");
  var before=d.Products.Select(p=>p.Id).OrderBy(v=>v).ToArray();var after=before.ToList();if(input.Link){if(after.Contains(product.Id))throw new RuleViolation("资料已关联当前型号。");if(after.Count>=20)throw new RuleViolation("每份资料最多关联 20 个型号。");after.Add(product.Id);}else if(!after.Remove(product.Id))throw new RuleViolation("资料未关联当前型号。");
  object Scope(IEnumerable<Guid> products)=>new{kind=products.Any()?"products":"unassigned",products=products.OrderBy(v=>v).Select(id=>id==product.Id?new KnowledgeProduct(product.Id,product.Code,product.Name):d.Products.Single(p=>p.Id==id)).ToArray()};
  return new("knowledge",input.Link?"link":"unlink",d.Id,d.Version,d.Title,JsonSerializer.SerializeToElement(Scope(before),ContextJson),JsonSerializer.SerializeToElement(Scope(after),ContextJson));
 }
 static async Task<(string Text,bool Prepared)> PrepareKnowledgeLink(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn turn,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"productId","documentId","link");var input=new AgentKnowledgeLinkInput(ReadReference(args.GetProperty("productId"),"$.productId"),ReadReference(args.GetProperty("documentId"),"$.documentId"),0,ReadBoolean(args.GetProperty("link"),"$.link"));input=input with{Version=ObservedVersion(guard,"knowledge",input.DocumentId)};if(!guard.Products.Contains(input.ProductId))throw new ToolArgumentsException("$.productId",expected:"已查询型号的真实 id",actual:"型号引用尚未查询");if(!guard.KnowledgeDocuments.Contains(input.DocumentId))throw new ToolArgumentsException("$.documentId",expected:"list_knowledge_documents 返回的资料 id",actual:"资料引用尚未查询");
  var preview=await KnowledgeLinkPreview(db,executor,input);audience.RequireAll("product.view");foreach(var viewer in audience)await KnowledgeService.Readable(db,viewer,input.DocumentId);
  await AddModuleProposal(db,requester,executor,conversation,turn,"knowledge",input.Link?"link":"unlink",input,preview);return("资料关联变更已准备，等待确认。",true);
 }
 static async Task<Guid> ConfirmKnowledgeLink(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentKnowledgeLinkInput>(p.PayloadJson)!;var preview=await KnowledgeLinkPreview(db,a,input);if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;var id=await KnowledgeService.ChangeProductLinkWithinAsync(db,a,new(input.ProductId,input.DocumentId,input.Version,p.Id),input.Link);if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Name);return id;
 }
}
