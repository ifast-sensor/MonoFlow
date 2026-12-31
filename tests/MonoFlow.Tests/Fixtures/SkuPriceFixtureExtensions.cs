using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Tests;
internal static class SkuPriceFixtureExtensions
{
 internal static async Task<Guid> SetDefaultSkuPricesAsync(this WorkspaceService workspace,Guid product,long productVersion,IReadOnlyList<PriceTier> tiers)
 {
  var sku=(await workspace.SpecificationsAsync(product)).Single(s=>s.IsDefault);
  return await workspace.SaveSpecificationPricesAsync(product,productVersion,new(sku.Id,sku.Version,tiers.ToList()));
 }
}
