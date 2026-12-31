using MonoFlow.Domain;
namespace MonoFlow.Application;
public partial interface IWorkspace
{
 Task<IReadOnlyList<ProductBrand>> ProductBrandsAsync(Guid company);
 Task SaveProductBrandAsync(Actor actor,ProductBrand brand);
}
public static class ProductBrandService
{
 public static async Task ValidateAsync(IWorkspace db,Actor actor,ProductBrand brand)
 {
  actor.Require("product.write");brand.Validate();var all=await db.ProductBrandsAsync(actor.CompanyId);
  BusinessExecutor.Version(all.SingleOrDefault(b=>b.Id==brand.Id)?.Version??0,brand.Version);
  if(all.Any(b=>b.Id!=brand.Id&&string.Equals(b.Name,brand.Name,StringComparison.OrdinalIgnoreCase)))throw new RuleViolation("已有同名厂商／品牌，请复用或检查停用项。");
 }
 public static async Task<Guid> SaveWithinAsync(IWorkspace db,Actor actor,ProductBrand brand){await ValidateAsync(db,actor,brand);await db.SaveProductBrandAsync(actor,brand);return brand.Id;}
 public static ProductBrand? Resolve(IReadOnlyList<ProductBrand> brands,Guid? id,Guid? previous=null)
 {
  if(id is null)return null;
  var brand=brands.SingleOrDefault(b=>b.Id==id)??throw new RuleViolation("厂商／品牌不存在。");
  if(!brand.Active&&id!=previous)throw new RuleViolation("不能选择已停用的厂商／品牌。");return brand;
 }
 public static async Task<ProductBrand?> ResolveAsync(IWorkspace db,Guid company,Guid? id,Guid? previous=null)=>Resolve(await db.ProductBrandsAsync(company),id,previous);
 public static async Task BindAsync(IWorkspace db,Actor actor,Product product)
 {
  var previous=product.Version==0?null:(await db.ProductAsync(actor.CompanyId,product.Id,false))?.BrandId;
  product.Brand=(await ResolveAsync(db,actor.CompanyId,product.BrandId,previous))?.Name??"";
 }
}
public sealed partial class WorkspaceService
{
 public Task<IReadOnlyList<ProductBrand>> ProductBrandsAsync()=>Run((db,a)=>{a.Require("product.view");return db.ProductBrandsAsync(a.CompanyId);});
 public Task<Guid> SaveProductBrandAsync(ProductBrand brand)=>Run((db,a)=>ProductBrandService.SaveWithinAsync(db,a,brand));
 public Task<Product> NewProductAsync()=>Run(async(db,a)=>{a.Require("product.write");var brand=(await db.ProductBrandsAsync(a.CompanyId)).SingleOrDefault(b=>b.Default&&b.Active);return new Product{BrandId=brand?.Id,Brand=brand?.Name??""};});
}
