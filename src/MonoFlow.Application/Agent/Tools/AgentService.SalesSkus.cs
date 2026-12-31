using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
    static void AddSalesSkuTool(Actor a,List<AgentTool> tools)
    {
        if(a.Has("product.view"))tools.Add(BusinessAgentQueries.Skus);
    }
    static async Task<(string Text,bool Prepared)> QuerySalesSkus(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,Guid conversation,JsonElement args,AgentGuard guard,EmbeddingQuery? vector,bool persist=true)
    {
        var input=args.Deserialize<BusinessAgentQueries.SkuSearch>(BusinessAgentQueries.Json)!;
        var bounded=await BusinessAgentQueries.SearchSkus(db,a,audience,input,vector);
        foreach(var sku in bounded.Items)if(sku.DisplayImageId is Guid image)guard.ProductImages[image]=sku.ProductVersion;
        foreach(var product in bounded.Items.GroupBy(s=>s.ProductId))RememberSpecifications(guard,product.Key,product.First().ProductVersion,product);
        guard.ProductPrices|=bounded.ReadPrices;if(persist)await db.UpdateAgentGuardAsync(a,conversation,guard);
        return(JsonSerializer.Serialize(bounded.Result,ContextJson),false);
    }
}
