using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddBrandTools(Actor a,List<AgentTool> tools)
 {
  if(a.Has("product.view")&&a.Has("product.write"))tools.Add(new("prepare_product_brand","准备新增或维护厂商／品牌。新增 id=null，changes.name 必填；修改 id 来自 list_product_brands，省略字段保留。active 控制启停，default 控制新建产品预选项；设默认会取消原默认，停用默认项需同时 default=false。名称依据用户或资料，不推断制造关系。不更改历史单据；复用现有提案确认，可用于 prepare_operations。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"id":{"type":["string","null"],"format":"uuid"},"changes":{"type":"object","additionalProperties":false,"minProperties":1,"properties":{"name":{"type":"string","maxLength":360},"active":{"type":"boolean"},"default":{"type":"boolean"}},"required":[]}},"required":["id","changes"]}""")));
 }
 internal static async Task<(string Text,bool Prepared)> QueryProductBrands(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  CheckObject(args);audience.RequireAll("product.view");var items=await db.ProductBrandsAsync(a.CompanyId);
  foreach(var b in items)guard.MasterEdits["product_brand/"+b.Id]=b.Version;

  return(JsonSerializer.Serialize(new{items},ContextJson),false);
 }
 static async Task<AgentMaintenancePreview> ProductBrandPreview(IWorkspace db,Actor a,ProductBrand brand)
 {
  await ProductBrandService.ValidateAsync(db,a,brand);var all=await db.ProductBrandsAsync(a.CompanyId);var old=all.SingleOrDefault(b=>b.Id==brand.Id);var previous=all.SingleOrDefault(b=>b.Default);
  object? Default(ProductBrand? b)=>b is null?null:new{b.Id,b.Name,b.Version};
  var next=brand.Default?brand:previous?.Id==brand.Id?null:previous;
  return new("product_brand",brand.Version==0?"create":"update",brand.Id,brand.Version,brand.Name,
   JsonSerializer.SerializeToElement(new{brand=old,defaultBrand=Default(previous)},ContextJson),JsonSerializer.SerializeToElement(new{brand,defaultBrand=Default(next)},ContextJson));
 }
 static async Task<(string Text,bool Prepared)> PrepareProductBrand(IWorkspace db,Actor a,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn turn,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"id","changes");audience.RequireAll("product.view");ProductBrand brand;
  if(args.GetProperty("id").ValueKind==JsonValueKind.Null)brand=new();
  else{var id=ReadReference(args.GetProperty("id"),"$.id");brand=(await db.ProductBrandsAsync(executor.CompanyId)).SingleOrDefault(b=>b.Id==id)??throw new RuleViolation("厂商／品牌不存在。");BusinessExecutor.Version(brand.Version,ObservedVersion(guard,"product_brand",id));}
  AgentMaintenanceService.Patch(brand,args.GetProperty("changes"),"name","active","default");var preview=await ProductBrandPreview(db,executor,brand);
  var payload=JsonSerializer.Serialize(brand);var json=JsonSerializer.Serialize(preview);const string kind="product_brand";var operation=brand.Version==0?"create":"update";
  var hash=operation=="create"?Hash(new{Kind=kind,Payload=payload,Preview=json}):Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=json});
  await db.AddAgentProposalAsync(a,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn.Id,RequestedBy=a.Id,ExecutorUserId=executor.Id,ContextRevision=turn.ContextRevision,AudienceStamp=turn.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=json,Hash=hash});return("厂商／品牌变更已准备，尚未保存。",true);
 }
 static Task ReadProductBrandProposal(IWorkspace db,Actor a,AgentProposal p){a.Require("product.view");return Task.CompletedTask;}
 static async Task<Guid> ConfirmProductBrand(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var brand=JsonSerializer.Deserialize<ProductBrand>(p.PayloadJson)!;var preview=await ProductBrandPreview(db,a,brand);var json=JsonSerializer.Serialize(preview);
  var hash=p.Operation=="create"?Hash(new{p.Kind,Payload=p.PayloadJson,Preview=json}):Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=json});
  if(hash!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await ProductBrandService.SaveWithinAsync(db,a,brand);if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,brand.Name);return id;
 }
}
