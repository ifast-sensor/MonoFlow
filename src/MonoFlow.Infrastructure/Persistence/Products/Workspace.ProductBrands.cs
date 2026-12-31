using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<ProductBrand>> ProductBrandsAsync(Guid company)=>Query<ProductBrand>("SELECT id,name,active,is_default AS default,version FROM product_brands WHERE company_id=@company ORDER BY is_default DESC,name,id",new{company});
 public async Task SaveProductBrandAsync(Actor a,ProductBrand b)
 {
  if(b.Default)await Execute("UPDATE product_brands SET is_default=false,version=version+1 WHERE company_id=@CompanyId AND id<>@Id AND is_default",new{a.CompanyId,b.Id});
  var args=new{a.CompanyId,b.Id,b.Name,b.Active,b.Default,b.Version};
  if(b.Version==0)await Execute("INSERT INTO product_brands(id,company_id,name,active,is_default) VALUES(@Id,@CompanyId,@Name,@Active,@Default)",args);
  else Changed(await Execute("UPDATE product_brands SET name=@Name,active=@Active,is_default=@Default,version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version",args));
  await Audit(a,"product.brand.save",b.Id,b.Name);
 }
}
