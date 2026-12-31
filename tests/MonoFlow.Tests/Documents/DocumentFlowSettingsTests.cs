using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
public sealed class DocumentFlowSettingsTests
{
    [Theory][InlineData("quotation")][InlineData("order")][InlineData("contract")][InlineData("shipment")]
    public void Default_workflows_bind_real_business_actions_and_have_reachable_finishes(string kind)=>DocumentFlowDefinition.Default(kind).Validate();
    [Fact] public void Custom_review_nodes_are_supported_but_business_facts_cannot_be_forged()
    {
        var d=DocumentFlowDefinition.Default("contract");d.Stages.Insert(1,new(){Key="review",Label="商务审核",Status="draft"});
        d.Transitions.Single(t=>t.Action=="approve").From="review";
        d.Transitions.Add(new(){Key="submit_review",From="draft",To="review",Label="提交审核",RoleId=Guid.NewGuid()});d.Validate();
        d.Transitions.Last().To="signed";Assert.Throws<RuleViolation>(d.Validate);
        d.Transitions.Last().To="review";d.Transitions.Last().RoleId=null;Assert.Throws<RuleViolation>(d.Validate);
        d.Transitions.Last().RoleId=Guid.NewGuid();d.Stages.Add(new(){Key="orphan",Label="孤立阶段"});Assert.Throws<RuleViolation>(d.Validate);
    }
    [Fact] public void Return_paths_recompute_completed_stages_without_deleting_prior_events()
    {
        var d=DocumentFlowDefinition.Default("contract");d.Stages.Insert(1,new(){Key="review",Label="商务审核",Status="draft"});
        var events=new DocumentFlowEvent[]{new("draft","review","advance","提交","","人",DateTime.UtcNow),new("review","draft","advance","退回","","人",DateTime.UtcNow)};
        var view=new DocumentFlowView(new("contract",Guid.NewGuid()),d,new(){Stage="draft"},events,[]);
        var state=DocumentProgressState.FromFlow(view,DocumentProgressState.Contract(new(){Status="draft"}));
        Assert.Equal("current",state.Steps[0].State);Assert.Equal("pending",state.Steps[1].State);Assert.Equal(2,view.Events.Count);
    }
    [Fact] public void Shipping_quantity_preserves_unit_boundaries()
    {
        var d=new SalesDocument{Status="confirmed",DeliveryStatus="partial",Lines=[new(){Quantity=10,ShippedQuantity=6,Unit="台"}]};
        Assert.Equal("6 / 10 台 · 60%",DocumentProgressState.Order(d).Quantity);
        d.Lines.Add(new(){Quantity=2,ShippedQuantity=2,Unit="只"});Assert.Equal("1 / 2",DocumentProgressState.Order(d).Quantity);
        d.DeliveryStatus="delivery_ended";Assert.True(DocumentProgressState.Order(d).Branches.Single(b=>b.Key=="delivery_ended").Selected);
    }
    [PostgreSqlFact] public Task Draft_save_and_publish_are_versioned_idempotent_and_authorized()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");
        await using var sql=new NpgsqlConnection(cs);var admin=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");var service=new DocumentFlowService(new FixedUser(admin),db);
        var d=await service.GetDraftAsync("shipment");d.Stages[1].Label=" 货物已发出 ";var save=Guid.NewGuid();await service.SaveDraftAsync(d,save);await service.SaveDraftAsync(d,save);
        Assert.Equal("已发货",(await service.GetPublishedAsync("shipment")).Stages[1].Label);
        var draft=await service.GetDraftAsync("shipment");Assert.NotEqual(Guid.Empty,draft.Id);Assert.Equal("货物已发出",draft.Stages[1].Label);
        var publish=Guid.NewGuid();await service.PublishAsync(draft,publish);await service.PublishAsync(draft,publish);
        Assert.Equal("货物已发出",(await service.GetPublishedAsync("shipment")).Stages[1].Label);
        await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveDraftAsync(draft,Guid.NewGuid()));
        Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM system_settings WHERE key LIKE 'flow.%'"));
        await sql.ExecuteAsync("UPDATE document_flow_definitions SET payload='[]'::jsonb WHERE active AND kind='shipment'");
        await Assert.ThrowsAsync<RuleViolation>(()=>service.GetPublishedAsync("shipment"));
    });
}
