using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record AgentCategoryUpdate(Guid Id,long Version,string Name,Guid? ParentId,bool Active);
public sealed partial class AgentService
{
 static void AddCategoryTools(Actor a,List<AgentTool> tools)
 {
  AddBrandTools(a,tools);
  if(a.Has("product.view")&&a.Has("product.write"))tools.Add(new("prepare_product_category","准备新建或修改产品分类提案。上级分类 id 或修改目标的分类 id 必须来自 list_product_categories 的完整回执，优先复用已有分类；name 是分类名称，parentId=null 表示顶级分类。新建时 id=null；修改时使用该回执返回的分类 id，版本由服务端核对；同一轮并行调用时，本工具可能先于分类查询执行并返回引用未查询。name 和 parentId 提交完整目标值，active=false 表示停用。可在 prepare_operations 中先建分类，再以 key.id 引用创建子分类或型号。停用不是删除，删除分类使用 prepare_record_deletion。提交后保存。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"name":{"type":"string"},"parentId":{"type":["string","null"],"format":"uuid"},"id":{"type":["string","null"],"format":"uuid","description":"新建填 null；修改使用分类目录返回的 id"},"active":{"type":["boolean","null"],"description":"修改时的启停；省略保留原值"}},"required":["name","parentId"]}""")));
 }
 static async Task<(string Text,bool Prepared)> PrepareCategory(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentTurnReferences references,AgentGuard guard)
 {
  CheckOptional(args,["name","parentId"],"id","active");var parent=args.GetProperty("parentId");Guid? parentId=parent.ValueKind==JsonValueKind.Null?null:ReadReference(parent,"$.parentId");
  if(parentId is Guid id&&!references.Categories.Contains(id))throw new ToolArgumentsException("$.parentId",expected:"已查询的启用分类或前项新建分类",actual:"上级分类尚未查询");
  audience.RequireAll("product.view");
  var name=ReadText(args.GetProperty("name"),"$.name");
  Guid? categoryId=args.TryGetProperty("id",out var idNode)&&idNode.ValueKind!=JsonValueKind.Null?ReadReference(idNode,"$.id"):null;
  if(categoryId is null)
  {
   var draft=new ProductCategoryDraft(Guid.NewGuid(),name,parentId);var preview=await ProductCategoryService.PrepareAsync(db,executor,draft);
   var payload=JsonSerializer.Serialize(draft);var previewJson=JsonSerializer.Serialize(preview);
   await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=running.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind="category",PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind="category",Payload=payload,Preview=previewJson})});
   return("分类提案已准备，等待确认，尚未保存。",true);
  }
  if(!guard.Categories.TryGetValue(categoryId.Value,out var version))throw new ToolArgumentsException("$.id",expected:"分类目录返回的 id",actual:"分类引用尚未查询");
  var current=(await db.CategoriesAsync(executor.CompanyId)).SingleOrDefault(c=>c.Id==categoryId.Value)??throw new RuleViolation("分类不存在。");
  var active=args.TryGetProperty("active",out var activeNode)&&activeNode.ValueKind!=JsonValueKind.Null?ReadBoolean(activeNode,"$.active"):current.Active;
  var category=new Category{Id=current.Id,Name=name,ParentId=parentId,Active=active,Version=version};
  await ProductCategoryService.ValidateAsync(db,executor,category);
  var update=new AgentCategoryUpdate(current.Id,version,name,parentId,active);
  var preview2=new AgentMaintenancePreview("category","update",current.Id,version,name,Snapshot(new{name=current.Name,parentId=current.ParentId,active=current.Active}),Snapshot(new{name,parentId,active}));
  await AddModuleProposal(db,requester,executor,conversation,running,"category","update",update,preview2);
  return("分类修改已准备，等待确认，尚未保存。",true);
 }
 static async Task<Guid> ConfirmCategoryUpdate(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentCategoryUpdate>(p.PayloadJson)!;var id=await ProductCategoryService.SaveWithinAsync(db,a,new Category{Id=input.Id,Name=input.Name,ParentId=input.ParentId,Active=input.Active,Version=input.Version});
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,input.Name);return id;
 }
 static async Task<AgentMaintenancePreview> CategoryUpdatePreview(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentCategoryUpdate>(p.PayloadJson)!;var current=(await db.CategoriesAsync(a.CompanyId)).SingleOrDefault(c=>c.Id==input.Id)??throw new RuleViolation("分类不存在。");
  return new("category","update",input.Id,current.Version,input.Name,Snapshot(new{name=current.Name,parentId=current.ParentId,active=current.Active}),Snapshot(new{name=input.Name,parentId=input.ParentId,active=input.Active}));
 }
 static async Task ReadCategoryUpdate(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentCategoryUpdate>(p.PayloadJson)!;a.Require("product.view");if(await db.CategoriesAsync(a.CompanyId) is var categories&&categories.All(c=>c.Id!=input.Id))throw new RuleViolation("分类不存在。");
 }
 static async Task ReadCategoryProposal(IWorkspace db,Actor viewer,AgentProposal p)
 {
  viewer.Require("product.view");
  if(p.State=="confirmed"&&p.ResultId is Guid id&&!(await db.CategoriesAsync(viewer.CompanyId)).Any(c=>c.Id==id))throw new RuleViolation("分类已不存在。");
 }
 static async Task<Guid> ConfirmCategory(IWorkspace db,Actor actor,AgentProposal p,bool record=true)
 {
  var draft=JsonSerializer.Deserialize<ProductCategoryDraft>(p.PayloadJson)!;var preview=await ProductCategoryService.PrepareAsync(db,actor,draft);
  if(Hash(new{p.Kind,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(actor,p.Id,"superseded");return Guid.Empty;}
  var id=await ProductCategoryService.CreateWithinAsync(db,actor,draft,p.Id);
  if(record)await db.ChangeAgentProposalAsync(actor,p.Id,"confirmed",id,preview.Name);return id;
 }
}
