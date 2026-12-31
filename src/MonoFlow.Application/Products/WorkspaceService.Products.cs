using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class WorkspaceService
{
    public Task<Product> ProductAsync(Guid id) => Query(async (db, actor) => { actor.Require("product.view"); return await db.ProductAsync(actor.CompanyId, id, actor.Has("product.price.read")) ?? throw new RuleViolation("型号不存在。"); });
    public Task<Guid> SaveProductAsync(Product product) => Run((db, actor) => SaveProductWithinAsync(db, actor, product));
    internal static async Task<Guid> SaveProductWithinAsync(IWorkspace db, Actor actor, Product product)
    {
        actor.Require("product.write"); product.CompanyId = actor.CompanyId;
        if(product.Version==0)product.Code=SalesMasterDataService.Code(product.Code,product.Id,"P");
        product.Validate();await ProductBrandService.BindAsync(db,actor,product);
        if (product.Version == 0 && product.Aliases.Count > 0) throw new RuleViolation("请保存型号后通过叫法提交与审核维护别名。");
        await db.SaveProductAsync(actor, product); return product.Id;
    }
    public Task<IReadOnlyList<Product>> ResolveAsync(string input) => Query((db, actor) => { actor.Require("product.view"); return db.ResolveAsync(actor.CompanyId, Rules.Required(input, "型号或别名", 100).ToUpperInvariant()); });
    public Task<IReadOnlyList<Category>> CategoriesAsync() => Query((db, actor) => { actor.Require("product.view"); return db.CategoriesAsync(actor.CompanyId); });
    public Task<Guid> SaveCategoryAsync(Category category) => Run((db, actor) => ProductCategoryService.SaveWithinAsync(db, actor, category));
}
