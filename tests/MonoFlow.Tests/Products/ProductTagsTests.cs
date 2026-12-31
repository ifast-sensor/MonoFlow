using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ProductTagsTests
{
    [Fact] public void Optional_tags_trim_deduplicate_and_enforce_limits()
    {
        Assert.Empty(ProductTags.Normalize([]));
        Assert.Equal(new[]{"监测", "Portable"}, ProductTags.Normalize([" 监测 ", "", "Portable", "portable", "监测"]));
        Assert.Equal(new[]{"试验", "Portable", "监测"}, ProductTags.Split("试验，Portable;监测\nportable"));
        Assert.Equal(new[]{"A, B"}, ProductTags.Normalize(["A, B"]));
        Assert.Throws<RuleViolation>(()=>ProductTags.Normalize(null));
        Assert.Throws<RuleViolation>(()=>ProductTags.Normalize([null!]));
        Assert.Throws<RuleViolation>(()=>ProductTags.Normalize([new string('a',101)]));
        Assert.Throws<RuleViolation>(()=>ProductTags.Normalize(Enumerable.Range(0,13).Select(n=>n.ToString())));
    }
    [Fact] public void Agent_schemas_offer_optional_tags_and_remove_series()
    {
        var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
        var tools=AgentService.AvailableTools(actor,true);
        var create=tools.Single(t=>t.Name=="prepare_product").Schema;
        Assert.Equal("array",create.GetProperty("properties").GetProperty("tags").GetProperty("type").GetString());
        Assert.DoesNotContain(create.GetProperty("required").EnumerateArray(),p=>p.GetString()=="tags");
        var update=tools.Single(t=>t.Name=="prepare_product_update").Schema;
        Assert.Contains("tags",update.GetRawText());Assert.DoesNotContain("series",update.GetRawText());
    }
}

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact] public Task Product_tags_save_search_and_reindex()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var p=await f.Workspace.ProductAsync(f.Product);
        p.Tags=[" 长期监测 ","Portable","portable","100%定制"];
        await f.Workspace.SaveProductAsync(p);p=await f.Workspace.ProductAsync(p.Id);
        Assert.Equal(new[]{"长期监测","Portable","100%定制"},p.Tags);
        Assert.Equal(f.Product,Assert.Single((await f.Workspace.ProductPageAsync(new(){Search="portable"})).Items).Id);
        Assert.Equal(f.Product,Assert.Single((await f.Workspace.ProductPageAsync(new(){Search="%"})).Items).Id);
        var stale=await f.Workspace.ProductAsync(p.Id);
        var embedding=new BusinessEmbedding();await DrainBusinessSearch(f,embedding);
        Assert.Contains("长期监测",await f.Sql.ExecuteScalarAsync<string>("SELECT string_agg(body,' ') FROM business_search_chunks WHERE entity_id=@Id",p));
        var hybrid=new WorkspaceService(new FixedUser(f.User),f.Db,embedding);
        Assert.Equal(f.Product,Assert.Single((await hybrid.ProductPageAsync(new(){Search="LONG-TERM"})).Items).Id);
        p.Tags=[];await f.Workspace.SaveProductAsync(p);
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveProductAsync(stale));
        Assert.Empty((await f.Workspace.ProductPageAsync(new(){Search="portable"})).Items);
        Assert.Empty((await hybrid.ProductPageAsync(new(){Search="LONG-TERM"})).Items);
        Assert.Empty((await f.Workspace.ProductAsync(p.Id)).Tags);
        var created=await f.Workspace.CreateSalesProductAsync(Guid.NewGuid(),new("TAG-QUICK","Quick tags",p.CategoryId,"台",100){Tags=["快捷创建"]});
        Assert.Equal(new[]{"快捷创建"},(await f.Workspace.ProductAsync(created)).Tags);
    });

    [PostgreSqlFact] public Task Agent_product_tags_create_update_omit_and_clear_use_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);var p=await f.Workspace.ProductAsync(f.Product);
        var s=await PrepareSequence(f,("list_product_categories",new{}),("prepare_product",new{code="TAG-AGENT",name="Agent tags",categoryId=p.CategoryId,unit="台",unitPrice=(decimal?)null,tags=new[]{"试验用"," Portable "}}));
        var preview=JsonSerializer.Deserialize<SalesProductPreview>(s.Proposal.PreviewJson)!;
        Assert.Equal(new[]{"试验用","Portable"},preview.Tags);
        Assert.Null(await f.Db.RunAsync(db=>db.ProductAsync(p.CompanyId,preview.Id,false)));
        var id=await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
        p=await f.Workspace.ProductAsync(id);Assert.Equal(preview.Tags,p.Tags);
        s=await PrepareSequence(f,("search_products",new{search=p.Code}),("get_product",new{id}),("prepare_product_update",new{id,changes=new{tags=new[]{"长期监测"}}}));
        Assert.Equal(preview.Tags,(await f.Workspace.ProductAsync(id)).Tags);
        Assert.Contains("tags",s.Proposal.PreviewJson);
        await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
        p=await f.Workspace.ProductAsync(id);Assert.Equal(new[]{"长期监测"},p.Tags);
        s=await PrepareSequence(f,("search_products",new{search=p.Code}),("get_product",new{id}),("prepare_product_update",new{id,changes=new{description="Only description"}}));
        await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
        p=await f.Workspace.ProductAsync(id);Assert.Equal(new[]{"长期监测"},p.Tags);
        s=await PrepareSequence(f,("search_products",new{search=p.Code}),("get_product",new{id}),("prepare_product_update",new{id,changes=new{tags=Array.Empty<string>()}}));
        await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
        Assert.Empty((await f.Workspace.ProductAsync(id)).Tags);
    });
}
