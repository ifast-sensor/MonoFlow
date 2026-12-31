using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
    public Task<IReadOnlyList<ProductSpecification>> ProductSpecificationsAsync(Guid company,Guid product,bool prices)=>Query<ProductSpecification>($"SELECT s.id,s.product_id,s.brand_id,coalesce(sb.name,pb.name,'') AS brand,s.code,s.name,s.active,s.is_default,s.version,s.values_json::text,s.image_id,coalesce(si.id,mi.id) AS display_image_id,coalesce(si.caption,mi.caption,'') AS image_caption,{(prices?"s.price_version,coalesce(v.tiers_json,'[]'::jsonb)::text AS prices_json":"0::bigint AS price_version,NULL::text AS prices_json")} FROM product_specifications s LEFT JOIN products p ON p.company_id=s.company_id AND p.id=s.product_id LEFT JOIN product_brands sb ON sb.company_id=s.company_id AND sb.id=s.brand_id LEFT JOIN product_brands pb ON pb.company_id=p.company_id AND pb.id=p.brand_id LEFT JOIN sku_price_versions v ON v.specification_id=s.id AND v.revision=s.price_version {SpecificationImageJoin} WHERE s.company_id=@company AND s.product_id=@product AND s.removed_at IS NULL ORDER BY s.code",new{company,product});
    // Expanded list rows fetch only one SQL page; no product detail/image or per-SKU lookup.
    public Task<PageResult<ProductSpecification>> ProductSpecificationsPageAsync(Guid company,Guid product,bool prices,ListQuery query)=>PageAsync<ProductSpecification>(
        $"s.id,s.product_id,s.code,s.name,s.active,s.is_default,s.version,s.values_json::text,{(prices?"s.price_version,coalesce(v.tiers_json,'[]'::jsonb)::text AS prices_json":"0::bigint AS price_version,NULL::text AS prices_json")}",
        "FROM product_specifications s"+(prices?" LEFT JOIN sku_price_versions v ON v.specification_id=s.id AND v.revision=s.price_version":""),
        "s.company_id=@company AND s.product_id=@product AND s.removed_at IS NULL",
        "s.is_default DESC,s.code,s.id",new{company,product},query);
    // One image resolution for specification maintenance and sales selection.
    const string SpecificationImageJoin="LEFT JOIN product_images_read si ON si.company_id=s.company_id AND si.product_id=s.product_id AND si.id=s.image_id AND si.active LEFT JOIN product_images_read mi ON mi.company_id=s.company_id AND mi.product_id=s.product_id AND mi.is_cover AND mi.is_shared AND mi.active AND s.image_id IS NULL";
    async Task SaveSkuPrices(Actor a,Guid product,Guid specification,IReadOnlyList<PriceTier> tiers)
    {
        var revision=await One<long>("UPDATE product_specifications SET price_version=price_version+1 WHERE company_id=@CompanyId AND product_id=@product AND id=@specification AND removed_at IS NULL RETURNING price_version",new{a.CompanyId,product,specification});
        await Execute("INSERT INTO sku_price_versions(company_id,product_id,specification_id,revision,tiers_json,created_by) VALUES(@CompanyId,@product,@specification,@revision,@json::jsonb,@Id)",new{a.CompanyId,product,specification,revision,json=JsonSerializer.Serialize(TierPricing.Normalize(tiers)),a.Id});
    }
    public async Task DeleteProductSpecificationAsync(Actor a,Guid product,long productVersion,Guid specification,long specificationVersion)
    {
        await TouchProduct(a,product,productVersion);
        Changed(await Execute("UPDATE product_specifications SET removed_at=clock_timestamp(),active=false,image_id=NULL,version=version+1 WHERE company_id=@CompanyId AND product_id=@product AND id=@specification AND version=@specificationVersion AND NOT is_default AND removed_at IS NULL",new{a.CompanyId,product,specification,specificationVersion}));
        await Audit(a,"product.specification.delete",specification,"删除非默认销售规格，已有单据继续使用规格快照");
    }
    public async Task SaveProductSpecificationsAsync(Actor a,Guid product,long version,IReadOnlyList<ProductSpecification> specifications)
    {
        var existing=await ProductSpecificationsAsync(a.CompanyId,product,true);
        await TouchProduct(a,product,version);
        var selected=specifications.SingleOrDefault(s=>s.IsDefault);
        if(selected is not null)await Execute("UPDATE product_specifications SET is_default=false,version=version+CASE WHEN id=ANY(@changed) THEN 0 ELSE 1 END WHERE company_id=@CompanyId AND product_id=@product AND is_default AND id<>@Id",new{a.CompanyId,product,selected.Id,changed=specifications.Select(s=>s.Id).ToArray()});
        foreach(var s in specifications){var args=new{a.CompanyId,product,s.Id,s.Code,s.Name,s.Active,s.IsDefault,s.Version,s.ValuesJson,s.ImageId,s.BrandId};
            if(s.Version==0)await Execute("INSERT INTO product_specifications(id,company_id,product_id,code,name,active,is_default,values_json,image_id,brand_id) VALUES(@Id,@CompanyId,@product,@Code,@Name,@Active,@IsDefault,@ValuesJson::jsonb,@ImageId,@BrandId)",args);
            else Changed(await Execute("UPDATE product_specifications SET code=@Code,name=@Name,active=@Active,is_default=@IsDefault,values_json=@ValuesJson::jsonb,image_id=@ImageId,brand_id=@BrandId,version=version+1 WHERE company_id=@CompanyId AND product_id=@product AND id=@Id AND version=@Version AND removed_at IS NULL",args));
            var old=existing.SingleOrDefault(x=>x.Id==s.Id);
            if(JsonSerializer.Serialize(old?.Prices??[])!=JsonSerializer.Serialize(s.Prices??[]))await SaveSkuPrices(a,product,s.Id,s.Prices??[]);
        }
        await Audit(a,"product.specifications",product,$"更新 {specifications.Count} 项销售规格；型号版本 {version} → {version+1}");
    }
}

internal sealed partial class Workspace
{
 public async Task SaveSpecificationPricesAsync(Actor a,Guid product,long productVersion,SpecificationPriceChange change)
 {
  await TouchProduct(a,product,productVersion);
  if(!await One<bool>("SELECT EXISTS(SELECT 1 FROM product_specifications WHERE company_id=@CompanyId AND product_id=@product AND id=@SpecificationId AND version=@SpecificationVersion AND removed_at IS NULL)",new{a.CompanyId,product,change.SpecificationId,change.SpecificationVersion}))throw new RuleViolation("规格已更新，请重新加载。");
  await SaveSkuPrices(a,product,change.SpecificationId,change.Tiers);
  await Audit(a,"product.price.write",change.SpecificationId,$"SKU 阶梯价格；共 {change.Tiers.Count} 档");
 }
}
