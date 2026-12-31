using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record ProductCategoryDraft(Guid Id,string Name,Guid? ParentId);
public sealed record ProductCategoryPreview(Guid Id,string Name,Guid? ParentId,string ParentName,long? ParentVersion);

// Manual editing and agent creation share the same hierarchy and duplicate checks.
public static class ProductCategoryService
{
 public static async Task ValidateAsync(IWorkspace db,Actor actor,Category category)
 {
  actor.Require("product.write");category.Name=Rules.Required(category.Name,"分类名称",80);
  if(category.Id==Guid.Empty)throw new RuleViolation("分类标识无效。");
  var categories=await db.CategoriesAsync(actor.CompanyId);
  if(categories.Any(c=>c.Id!=category.Id&&c.ParentId==category.ParentId&&string.Equals(c.Name,category.Name,StringComparison.OrdinalIgnoreCase)))throw new RuleViolation("同一上级下已有同名分类，请复用或检查停用分类。","operation_conflict");
  var previous=categories.FirstOrDefault(c=>c.Id==category.Id);
  var requireActiveParents=previous is null||previous.ParentId!=category.ParentId||!previous.Active&&category.Active;
  var visited=new HashSet<Guid>{category.Id};var parent=category.ParentId;
  while(parent is not null){
   if(!visited.Add(parent.Value))throw new RuleViolation("分类不能形成循环。");
   var found=categories.FirstOrDefault(c=>c.Id==parent)??throw new RuleViolation("上级分类不存在。");
   if(requireActiveParents&&!found.Active)throw new RuleViolation("不能使用已停用的上级分类。");parent=found.ParentId;
  }
 }
 public static async Task<Guid> SaveWithinAsync(IWorkspace db,Actor actor,Category category)
 {await ValidateAsync(db,actor,category);await db.SaveCategoryAsync(actor,category);return category.Id;}
 public static async Task<ProductCategoryPreview> PrepareAsync(IWorkspace db,Actor actor,ProductCategoryDraft draft)
 {
  actor.Require("product.view");var category=new Category{Id=draft.Id,Name=draft.Name,ParentId=draft.ParentId};await ValidateAsync(db,actor,category);
  var categories=await db.CategoriesAsync(actor.CompanyId);
  if(categories.Any(c=>c.Id==draft.Id))throw new RuleViolation("分类已存在，请重新查询。","operation_conflict");
  var parent=categories.SingleOrDefault(c=>c.Id==draft.ParentId);
  return new(draft.Id,category.Name,draft.ParentId,parent?.Name??"",parent?.Version);
 }
 public static Task<Guid> CreateWithinAsync(IWorkspace db,Actor actor,ProductCategoryDraft draft,Guid key)=>BusinessExecutor.Once(db,actor,"category.create-proposal",key,draft,async()=>{
  var preview=await PrepareAsync(db,actor,draft);
  return await SaveWithinAsync(db,actor,new(){Id=draft.Id,Name=preview.Name,ParentId=draft.ParentId});
 });
}
