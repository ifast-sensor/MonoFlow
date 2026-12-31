using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class WorkspaceDraftTests
{
    [Fact]
    public void Object_edit_routes_share_a_tab_but_other_objects_and_new_drafts_do_not()
    {
        var one=Guid.NewGuid();var two=Guid.NewGuid();
        Assert.Equal(WorkspaceTabs.Group($"orders/{one}").Key,WorkspaceTabs.Group($"orders/{one}/edit").Key);
        Assert.NotEqual(WorkspaceTabs.Group($"orders/{one}").Key,WorkspaceTabs.Group($"orders/{two}").Key);
        Assert.NotEqual(WorkspaceTabs.Group($"orders/new?draft={one}").Key,WorkspaceTabs.Group($"orders/new?draft={two}").Key);
        Assert.NotEqual(WorkspaceTabs.Group($"contracts/new?order={one}").Key,WorkspaceTabs.Group($"contracts/new?order={two}").Key);
        Assert.NotEqual(WorkspaceTabs.Group($"shipments/new?loan={one}").Key,WorkspaceTabs.Group($"shipments/new?loan={two}").Key);
        Assert.NotEqual(WorkspaceTabs.Group($"shipments/new?loan={one}").Key,WorkspaceTabs.Group("shipments/new").Key);
        Assert.NotEqual(WorkspaceTabs.Group($"shipments?loan={one}").Key,WorkspaceTabs.Group("shipments").Key);
        Assert.Null(InternalTabRoutes.Match($"shipments?loan={one}"));
        Assert.Equal("access",WorkspaceTabs.Group("settings/roles").Key);
        Assert.Equal("xiaoyi",WorkspaceTabs.Group("xiaoyi/preferences").Key);
    }

    [Fact]
    public void Saving_a_new_draft_merges_into_its_object_tab_and_keeps_other_tabs()
    {
        var tabs=new WorkspaceTabs();var id=Guid.NewGuid();
        tabs.Visit("orders/new");tabs.Visit("customers");
        tabs.Replace(WorkspaceTabs.Group("orders/new").Key,$"orders/{id}");
        tabs.Title(WorkspaceTabs.Group($"orders/{id}").Key,"SO-2026-000001");
        tabs.Visit($"orders/{id}/edit");
        Assert.Equal(3,tabs.Items.Count);
        Assert.Equal("SO-2026-000001",tabs.Items[1].Title);
        Assert.Equal($"/orders/{id}/edit",tabs.Items[1].Url);
        Assert.Equal("customers",tabs.Items[2].Key);
    }

    [Fact]
    public void Closing_does_not_allow_late_component_disposal_to_resurrect_the_draft()
    {
        using var drafts=new WorkspaceDrafts();drafts.Bind(Guid.NewGuid(),Guid.NewGuid());
        drafts.Open("one");drafts.Track("one",new State("private price"),true);
        drafts.Track("one:delivery",new State("private address"),true);
        Assert.True(drafts.Any);
        drafts.Discard("one");drafts.Track("one",new State("late dispose"),true);
        drafts.Track("one:delivery",new State("late delivery dispose"),true);
        Assert.False(drafts.Any);Assert.Null(drafts.Read<State>("one"));
        drafts.Open("one");drafts.Track("one",new State("new input"),true);
        Assert.Equal("new input",drafts.Read<State>("one")?.Text);
        drafts.Track("one",new State("saved"),false);Assert.False(drafts.Any);
    }

    [Fact]
    public void Account_or_company_change_clears_private_input()
    {
        using var drafts=new WorkspaceDrafts();var company=Guid.NewGuid();var user=Guid.NewGuid();
        drafts.Bind(company,user);drafts.Track("one",new State("private"),true);
        drafts.Bind(company,user);Assert.True(drafts.Any);
        drafts.Bind(company,Guid.NewGuid());Assert.False(drafts.Any);
        drafts.Track("one",new State("another private"),true);
        drafts.Bind(Guid.NewGuid(),user);Assert.False(drafts.Any);
    }
    [Fact]
    public void Saving_commerce_preserves_unsaved_delivery_input_for_version_review()
    {
        using var drafts=new WorkspaceDrafts();drafts.Bind(Guid.NewGuid(),Guid.NewGuid());
        drafts.Track("orders:one",new State("terms"),true);
        drafts.Track("orders:one:delivery",new State("address"),true);
        drafts.Clear("orders:one");
        Assert.Null(drafts.Read<State>("orders:one"));
        Assert.Equal("address",drafts.Read<State>("orders:one:delivery")?.Text);
        Assert.True(drafts.IsDirty("orders:one"));
    }
    sealed record State(string Text);
}
