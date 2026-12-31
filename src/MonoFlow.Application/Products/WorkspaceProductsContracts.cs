using MonoFlow.Domain;
namespace MonoFlow.Application;

public partial interface IWorkspace
{
    Task<Product?> ProductAsync(Guid company, Guid id, bool includePrice);
    Task SaveProductAsync(Actor actor, Product product);
    Task<IReadOnlyList<Product>> ResolveAsync(Guid company, string input);
    Task<IReadOnlyList<Category>> CategoriesAsync(Guid company);
    Task SaveCategoryAsync(Actor actor, Category category);
}
