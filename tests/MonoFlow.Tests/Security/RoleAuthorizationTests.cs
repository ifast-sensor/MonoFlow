using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed class RoleAuthorizationTests
{
    [Fact] public void Every_permission_has_one_module_and_valid_default_scope()
    {
        Assert.Equal(RoleAuthorization.Modules.Length,RoleAuthorization.Modules.Select(m=>m.Key).Distinct().Count());
        foreach(var p in PermissionCatalog.All){Assert.Single(RoleAuthorization.Modules,m=>m.Key==RoleAuthorization.Module(p.Code));PermissionCatalog.Validate([new(p.Code,PermissionCatalog.AllowedScopes(p.Code)[0])]);}
        Assert.Equal(DataScope.Owner,PermissionCatalog.AllowedScopes("shipment.print")[0]);
        Assert.Contains(DataScope.Delivery,PermissionCatalog.AllowedScopes("shipment.print"));
    }
    [Fact] public void Visible_selection_preserves_hidden_grants_and_existing_scopes()
    {
        var role=new RoleInfo{Grants=[new("quotation.view",DataScope.Business),new("quotation.write",DataScope.All),new("order.view",DataScope.Delivery)]};
        RoleAuthorization.Select(role,["quotation.view","quotation.write","quotation.print","quotation.print"],true);
        Assert.Equal(4,role.Grants.Count);Assert.Contains(new Grant("quotation.view",DataScope.Business),role.Grants);Assert.Contains(new Grant("quotation.write",DataScope.All),role.Grants);Assert.Contains(new Grant("quotation.print",DataScope.Owner),role.Grants);
        RoleAuthorization.Select(role,["quotation.print"],false);
        Assert.Equal(3,role.Grants.Count);Assert.Contains(new Grant("order.view",DataScope.Delivery),role.Grants);
        RoleAuthorization.Select(role,[],false);Assert.Equal(3,role.Grants.Count);
        RoleAuthorization.Select(role,["shipment.print","product.view"],true);PermissionCatalog.Validate(role.Grants);
    }
    [Fact] public void Invalid_selection_cannot_partially_change_role()
    {
        var role=new RoleInfo{Grants=[new("order.view",DataScope.Business)]};
        Assert.Throws<RuleViolation>(()=>RoleAuthorization.Select(role,["quotation.view","unknown"],true));
        Assert.Throws<RuleViolation>(()=>RoleAuthorization.Select(role,["order.view","unknown"],false));
        Assert.Equal(new Grant("order.view",DataScope.Business),Assert.Single(role.Grants));
    }
    [Fact] public void Capability_descriptions_reference_real_tools_and_only_expose_supported_deletion()
    {
        var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"admin",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
        Assert.DoesNotContain(AgentService.AvailableTools(actor),t=>t.Name=="prepare_business_action");
        var tools=AgentService.AvailableTools(actor,stateActions:true).Select(t=>t.Name).ToHashSet();
        foreach(var p in PermissionCatalog.All)foreach(var tool in AgentPermissionCapabilities.For(p.Code).Tools)Assert.Contains(tool,tools);
        foreach(var p in PermissionCatalog.All.Where(p=>p.Code.StartsWith("system.")||p.Code.EndsWith(".delete")&&p.Code!="product.delete"))Assert.Empty(AgentPermissionCapabilities.For(p.Code).Tools);
        Assert.Contains("prepare_quotation",AgentPermissionCapabilities.For("quotation.write").Tools);
        Assert.Contains("prepare_sku_delete",AgentPermissionCapabilities.For("product.delete").Tools);
        Assert.Contains("prepare_sku_prices",AgentPermissionCapabilities.For("product.price.write").Tools);
        Assert.Equal("查看 SKU 价格",PermissionCatalog.All.Single(p=>p.Code=="product.price.read").Label);
        Assert.Equal("维护 SKU 价格",PermissionCatalog.All.Single(p=>p.Code=="product.price.write").Label);
        PermissionCatalog.Validate([new("product.price.read",DataScope.All),new("product.price.write",DataScope.All)]);
        Assert.DoesNotContain(AgentService.AvailableTools(actor with{Grants=[]}),t=>t.Name=="prepare_quotation");
    }
}
