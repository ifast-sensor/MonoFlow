using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public async Task<Product?> ProductAsync(Guid company, Guid id, bool includePrice)
    {
        var p = await One<Product>("SELECT p.*,(SELECT b.name FROM product_brands b WHERE b.company_id=p.company_id AND b.id=p.brand_id) AS brand,c.name AS category_name FROM products p JOIN product_categories c ON c.id=p.category_id WHERE p.company_id=@company AND p.id=@id", new { company, id });
        if (p is null) return null;
        p.Aliases = (await Query<string>("SELECT alias FROM product_aliases WHERE company_id=@company AND product_id=@id AND active ORDER BY alias", new { company, id })).ToList();
        if(includePrice){var sku=(await ProductSpecificationsAsync(company,id,true)).SingleOrDefault(s=>s.IsDefault);p.DefaultSkuPrices=sku?.Prices??[];p.DefaultSkuPriceVersion=sku?.PriceVersion??0;}
        return p;
    }
    public async Task SaveProductAsync(Actor actor, Product p)
    {
        if (!await connection.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM product_categories c WHERE c.id=@CategoryId AND c.company_id=@CompanyId AND (c.active OR EXISTS(SELECT 1 FROM products existing WHERE existing.company_id=@CompanyId AND existing.id=@Id AND existing.category_id=c.id)))",new{p.CompanyId,p.CategoryId,p.Id}, transaction)) throw new RuleViolation("请选择启用的产品分类。");
        var oldKind=await One<string>("SELECT kind FROM products WHERE company_id=@CompanyId AND id=@Id FOR UPDATE",p);
        if(oldKind is not null&&oldKind!=p.Kind&&await One<bool>("SELECT EXISTS(SELECT 1 FROM quotation_items WHERE company_id=@CompanyId AND product_id=@Id UNION ALL SELECT 1 FROM order_items WHERE company_id=@CompanyId AND product_id=@Id UNION ALL SELECT 1 FROM contract_version_items WHERE company_id=@CompanyId AND product_id=@Id)",p))throw new RuleViolation("已有业务引用的目录项不能切换实物或服务类型，请新建目录项。");
        var oldCategory = await One<Guid?>("SELECT category_id FROM products WHERE id=@Id AND company_id=@CompanyId", p);
        if (oldCategory is not null && oldCategory != p.CategoryId && await connection.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM product_parameter_values WHERE product_id=@Id AND company_id=@CompanyId)", p, transaction))
            throw new RuleViolation("已有参数记录的型号不能直接更换分类，请新建型号以保留参数含义。");
        var args = new { p.Id, p.CompanyId, p.CategoryId, p.Kind, p.Code, p.Name, p.Tags, p.Unit, p.BrandId, p.Description, p.Active, p.FulfillmentBlocked, p.Version, by = actor.Id };
        if (p.Version == 0) await Execute("INSERT INTO products(id,company_id,category_id,kind,code,name,tags,unit,brand_id,description,active,fulfillment_blocked,created_by,updated_by) VALUES(@Id,@CompanyId,@CategoryId,@Kind,@Code,@Name,@Tags,@Unit,@BrandId,@Description,@Active,@FulfillmentBlocked,@by,@by)", args);
        else Changed(await Execute("UPDATE products SET category_id=@CategoryId,kind=@Kind,code=@Code,name=@Name,tags=@Tags,unit=@Unit,brand_id=@BrandId,description=@Description,active=@Active,fulfillment_blocked=@FulfillmentBlocked,version=version+1,updated_at=now(),updated_by=@by WHERE id=@Id AND company_id=@CompanyId AND version=@Version", args));
        if(p.Version==0)await Execute("INSERT INTO product_specifications(id,company_id,product_id,code,name,is_default,values_json) VALUES(@sku,@CompanyId,@Id,@Code,'默认规格',true,'[]'::jsonb)",new{sku=p.Id,p.CompanyId,p.Id,Code=p.Code==SalesMasterDataService.Code("",p.Id,"P")?SalesMasterDataService.Code("",p.Id,"SKU"):p.Code});
        await Audit(actor, p.Version == 0 ? "product.create" : "product.update", p.Id, $"型号 {p.Code}；版本 {p.Version} → {p.Version + 1}；启用 {p.Active}");
    }
    public Task<IReadOnlyList<Product>> ResolveAsync(Guid company, string input) => Query<Product>("SELECT p.*,(SELECT b.name FROM product_brands b WHERE b.company_id=p.company_id AND b.id=p.brand_id) AS brand,c.name AS category_name FROM products p JOIN product_categories c ON c.id=p.category_id WHERE p.company_id=@company AND p.active AND (p.code=@input OR EXISTS(SELECT 1 FROM product_aliases a WHERE a.product_id=p.id AND a.alias=@input AND a.active)) ORDER BY p.code LIMIT 100", new { company, input });
    public Task<IReadOnlyList<Category>> CategoriesAsync(Guid company) => Query<Category>("SELECT * FROM product_categories WHERE company_id=@company ORDER BY name", new { company });
    public async Task SaveCategoryAsync(Actor actor, Category c)
    {
        // Serializable transaction protects ancestor checks against concurrent reparenting.
        var args = new { c.Id, actor.CompanyId, c.ParentId, c.Name, c.Active, c.Version };
        if (c.Version == 0) await Execute("INSERT INTO product_categories(id,company_id,parent_id,name,active) VALUES(@Id,@CompanyId,@ParentId,@Name,@Active)", args);
        else Changed(await Execute("UPDATE product_categories SET parent_id=@ParentId,name=@Name,active=@Active,version=version+1 WHERE id=@Id AND company_id=@CompanyId AND version=@Version", args));
        await Audit(actor, "category.save", c.Id, $"分类 {c.Name}；版本 {c.Version} → {c.Version + 1}");
    }
}
