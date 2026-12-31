using MonoFlow.Domain;
using MonoFlow.Application;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class InternalTabTests
{
    [Theory]
    [InlineData("orders")][InlineData("quotations")][InlineData("contracts")][InlineData("shipments")][InlineData("loans")]
    public void Customer_business_lists_have_isolated_workspace_tabs_and_queries(string route)
    {
        var id=Guid.NewGuid();var path=$"{route}?customer={id}";
        Assert.Equal($"{route}:customer:{id}",WorkspaceTabs.Group(path).Key);
        Assert.NotEqual(WorkspaceTabs.Group(route).Key,WorkspaceTabs.Group(path).Key);
        Assert.Null(InternalTabRoutes.Match(path));
        var tabs=new WorkspaceTabs();tabs.Visit(route);tabs.Visit(path);tabs.Visit($"{route}?customer={Guid.NewGuid()}");
        Assert.Equal(4,tabs.Items.Count);
        var state=new WorkspaceListState();state.Bind(Guid.NewGuid(),Guid.NewGuid());
        state.Save(WorkspaceTabs.Group(path).Key,new SalesQuery{CustomerId=id,Search="设备",Page=2});
        Assert.Null(state.Open<SalesQuery>(route).CustomerId);
        var restored=state.Open<SalesQuery>(WorkspaceTabs.Group(path).Key);Assert.Equal(id,restored.CustomerId);Assert.Equal(2,restored.Page);
    }
    [Theory]
    [InlineData("system/template-defaults", "quotations/templates")]
    [InlineData("system/template-defaults?kind=shipment", "shipments/templates")]
    public void Legacy_default_settings_do_not_open_an_extra_workspace_tab(string legacy,string destination)
    {
        var workspace=new WorkspaceTabs();workspace.Visit(legacy);workspace.Visit(destination);
        Assert.Equal(2,workspace.Items.Count);Assert.Equal("/"+destination,workspace.Items[1].Url);
    }
    [Theory]
    [InlineData("quotations", "quotations/templates", 2)]
    [InlineData("shipments", "shipments/templates", 2)]
    [InlineData("tasks", "notifications", 2)]
    [InlineData("products", "products/aliases", 2)]
    [InlineData("settings", "settings/audit", 4)]
    [InlineData("agent/models", "agent/knowledge", 3)]
    [InlineData("system", "system/backups", 5)]
    [InlineData("system/display", "system/document-processing", 5)]
    [InlineData("system/signing-parties", "system/flows", 4)]
    [InlineData("system/numbers", "system/delivery", 4)]
    public void Sibling_routes_share_workspace_but_select_distinct_panels(string first, string second, int count)
    {
        var a = InternalTabRoutes.Match(first)!;
        var b = InternalTabRoutes.Match("/" + second)!;
        Assert.Equal(count, b.Items.Count);
        Assert.Equal(a.Key, b.Key);
        Assert.Equal(WorkspaceTabs.Group(first).Key, WorkspaceTabs.Group(second).Key);
        Assert.NotEqual(a.Selected.Id, b.Selected.Id);
        Assert.NotEqual(a.Selected.PanelId, b.Selected.PanelId);
        var workspace = new WorkspaceTabs();
        workspace.Visit(first); workspace.Visit(second); workspace.Visit(first);
        Assert.Equal(2, workspace.Items.Count);
        Assert.Equal("/" + first, workspace.Items[1].Url);
    }

    [Fact]
    public void Record_tabs_are_scoped_to_the_record_and_permissions_filter_siblings()
    {
        var id = Guid.NewGuid();
        var reader = ActorWith("product.view");
        var basic = InternalTabRoutes.Match($"products/{id}", reader, true)!;
        var parameters = InternalTabRoutes.Match($"products/{id}/parameters", reader, true)!;
        Assert.Equal(5, basic.Items.Count);
        Assert.Equal(basic.Key, parameters.Key);
        Assert.DoesNotContain(basic.Items, t => t.Path.EndsWith("/documents"));
        Assert.Null(InternalTabRoutes.Match($"products/{id}/documents", reader, true));
        Assert.NotEqual(basic.Key, InternalTabRoutes.Match($"products/{Guid.NewGuid()}")!.Key);
        Assert.Equal(4, InternalTabRoutes.Match($"customers/{id}/collaboration", ActorWith("customer.view"), true)!.Items.Count);
        Assert.Null(InternalTabRoutes.Match($"customers/{id}/activities", ActorWith("customer.view") with { CustomerId=id }, true));
    }

    [Fact]
    public void Template_only_and_restricted_system_users_do_not_get_forbidden_tabs()
    {
        var templates = InternalTabRoutes.Match("quotations/templates", ActorWith("template.manage"), true)!;
        Assert.Single(templates.Items);
        Assert.Equal("quotations/templates", templates.Selected.Path);
        var system = InternalTabRoutes.Match("system", ActorWith("system.info"), true)!;
        Assert.Equal(new[] { "system", "system/document-processing", "system/operations" }, system.Items.Select(t => t.Path));
        Assert.Null(InternalTabRoutes.Match("system/backups", ActorWith("system.info"), true));
        Assert.NotNull(InternalTabRoutes.Match("system/document-processing", ActorWith("system.info"), true));
        Assert.Equal("system/document-processing",InternalTabRoutes.Match("system/document-processing",ActorWith("system.setting"),true)!.Selected.Path);
    }

    [Fact]
    public void Business_and_system_settings_keep_separate_workspace_tabs_and_permissions()
    {
        var business = InternalTabRoutes.Match("system/flows", ActorWith("business.setting"), true)!;
        Assert.Equal("business", business.Key);
        Assert.Equal(new[] { "system/signing-parties", "system/flows" }, business.Items.Select(t => t.Path));
        Assert.Null(InternalTabRoutes.Match("system/flows", ActorWith("system.setting"), true));
        Assert.Null(InternalTabRoutes.Match("system/display", ActorWith("business.setting"), true));
        Assert.Single(InternalTabRoutes.Match("system/numbers", ActorWith("system.number"), true)!.Items);
        Assert.Single(InternalTabRoutes.Match("system/delivery", ActorWith("system.delivery"), true)!.Items);

        var workspace = new WorkspaceTabs();
        workspace.Visit("system/display"); workspace.Visit("system/flows"); workspace.Visit("system/numbers");
        Assert.Equal(3, workspace.Items.Count);
        Assert.Contains(workspace.Items, t => t.Key == "business" && t.Title == "业务设置" && t.Url == "/system/numbers");
        Assert.Contains(workspace.Items, t => t.Key == "system" && t.Url == "/system/display");
        Assert.Equal("business", WorkspaceTabs.Group("/system/delivery?from=order").Key);
    }

    [Theory]
    [InlineData("quotations/new")]
    [InlineData("orders/11111111-1111-1111-1111-111111111111/edit")]
    [InlineData("quotations/templates/11111111-1111-1111-1111-111111111111")]
    [InlineData("products/new")]
    [InlineData("knowledge/11111111-1111-1111-1111-111111111111/correct")]
    [InlineData("system/language")]
    public void Commands_details_and_personal_preferences_do_not_become_sibling_tabs(string path)
        => Assert.Null(InternalTabRoutes.Match(path));

    [Fact]
    public void Closing_inbox_discards_both_panel_queries_and_account_switch_clears_them()
    {
        var state = new WorkspaceListState();
        var company = Guid.NewGuid();
        state.Bind(company, Guid.NewGuid());
        state.Save("tasks:items", new InboxTabQuery { History = true, PageSize = 50, Page = 2 });
        state.Save("tasks:notifications", new InboxTabQuery { History = false, PageSize = 10 });
        Assert.True(state.Open<InboxTabQuery>("tasks:items").History);
        Assert.Equal(10, state.Open<InboxTabQuery>("tasks:notifications").PageSize);
        state.Discard("tasks");
        state.Save("tasks:items", new InboxTabQuery { History = true }); // late disposal
        Assert.False(state.Open<InboxTabQuery>("tasks:items").History);
        Assert.Equal(20, state.Open<InboxTabQuery>("tasks:notifications").PageSize);
        state.Save("tasks:items", new InboxTabQuery { History = true, PageSize = 100 });
        Assert.Equal(100, state.Open<InboxTabQuery>("tasks:items").PageSize); // reopening enables new snapshots
        state.Save("knowledge:search:", new KnowledgeLibraryQuery { Search = "private query", Searched = true });
        state.Bind(company, Guid.NewGuid());
        Assert.Empty(state.Open<KnowledgeLibraryQuery>("knowledge:search:").Search);
    }

    static Actor ActorWith(params string[] permissions) => new(Guid.NewGuid(), Guid.NewGuid(), "test", true,
        permissions.Select(p => new Grant(p, DataScope.All)).ToArray());
}
