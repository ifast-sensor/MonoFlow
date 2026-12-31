using Microsoft.AspNetCore.WebUtilities;
using MonoFlow.Application;
using MonoFlow.Web;
using MonoFlow.Domain;
using Microsoft.JSInterop;
using Xunit;
namespace MonoFlow.Tests;

public sealed class DocumentNavigationTests
{
    [Fact]
    public async Task List_scroll_restore_waits_for_rows_instead_of_clamping_to_an_empty_page()
    {
        var js=new ScrollCalls();var page=new LoadingList(js);
        page.Open(new Actor(Guid.NewGuid(),Guid.NewGuid(),"reader",true,[]));
        await page.AfterRender();Assert.Empty(js.Calls);
        page.Ready=true;await page.AfterRender();Assert.Equal("monoTabs.list",Assert.Single(js.Calls).Id);Assert.Equal(true,js.Calls[0].Args[1]);
        await page.AfterRender();Assert.Equal(false,js.Calls[1].Args[1]);
    }
    sealed class LoadingList:WorkspaceListComponentBase<ListQuery>
    {
        public bool Ready{get;set;}protected override bool ListScrollReady=>Ready;
        public LoadingList(IJSRuntime js){ListState=new();ListJs=js;}
        public void Open(Actor actor)=>RestoreList(actor,"orders");
        public Task AfterRender()=>base.OnAfterRenderAsync(false);
    }
    sealed class ScrollCalls:IJSRuntime
    {
        public List<(string Id,object?[] Args)> Calls{get;}=[];
        public ValueTask<T> InvokeAsync<T>(string identifier,object?[]? args){Calls.Add((identifier,args??[]));return ValueTask.FromResult(default(T)!);}
        public ValueTask<T> InvokeAsync<T>(string identifier,CancellationToken token,object?[]? args)=>InvokeAsync<T>(identifier,args);
    }
    [Fact]
    public void Returning_to_an_earlier_list_restores_its_inputs_even_after_another_view_changed()
    {
        var state=new WorkspaceListState();var company=Guid.NewGuid();state.Bind(company,Guid.NewGuid());
        var key="orders:customer:"+Guid.NewGuid();var query=new SalesQuery{Status="confirmed",Search="设备",Page=3,PageSize=50};
        var token=state.RememberReturn(key,query);query.Search="另一个查询";query.Status="all";query.Page=1;state.Save(key,query);
        var original=state.ReadReturn<SalesQuery>(key,token)!;
        Assert.Equal("设备",original.Search);Assert.Equal("confirmed",original.Status);Assert.Equal(3,original.Page);Assert.Equal(50,original.PageSize);
        var updated=state.RememberReturn(key,query);Assert.NotEqual(token,updated);
        var origin=DocumentNavigation.WithView($"orders?customer={Guid.NewGuid()}&status=confirmed&view={Guid.NewGuid()}",token);
        Assert.Equal(token.ToString(),QueryHelpers.ParseQuery(new Uri("https://workspace.local/"+origin).Query)["view"]);
        state.Bind(company,Guid.NewGuid());Assert.Null(state.ReadReturn<SalesQuery>(key,token));
    }
    [Theory]
    [InlineData("https://example.com/orders")][InlineData("//example.com/orders")]
    [InlineData("javascript:alert(1)")][InlineData("/\\example.com/orders")]
    [InlineData("orders\n")][InlineData("settings")][InlineData("orders/invalid")]
    [InlineData("customers/../settings")][InlineData("orders/new/extra")]
    public void Return_destinations_reject_external_or_unrelated_locations(string value)=>Assert.Null(DocumentNavigation.LocalReturn(value));

    [Fact]
    public void Return_chain_preserves_customer_status_and_detail_section_without_double_encoding()
    {
        var customer=Guid.NewGuid();var order=Guid.NewGuid();var contract=Guid.NewGuid();
        var origin=$"orders?customer={customer}&status=confirmed";
        var detail=DocumentNavigation.Link($"orders/{order}?section=delivery",origin);
        var contractLink=DocumentNavigation.Link($"contracts/{contract}?fromOrder={order}",detail);
        var backToOrder=QueryHelpers.ParseQuery(new Uri("https://workspace.local/"+contractLink).Query)["returnTo"].ToString();
        Assert.Equal(detail,DocumentNavigation.LocalReturn(backToOrder));
        var backToList=QueryHelpers.ParseQuery(new Uri("https://workspace.local/"+backToOrder).Query)["returnTo"].ToString();
        Assert.Equal(origin,DocumentNavigation.LocalReturn(backToList));
        Assert.Equal("返回订单",DocumentNavigation.ReturnLabel(backToOrder,"返回列表"));
        Assert.Equal("返回列表",DocumentNavigation.ReturnLabel(backToList,"返回订单"));
        Assert.Equal($"shipments/new?order={order}",DocumentNavigation.LocalReturn($"/shipments/new?order={order}"));
    }

    [Fact]
    public void Attention_filters_keep_independent_queries_and_discard_with_their_customer_tab()
    {
        var state=new WorkspaceListState();state.Bind(Guid.NewGuid(),Guid.NewGuid());
        var key=$"orders:customer:{Guid.NewGuid()}";var focused=key+DocumentNavigation.FilterScope("confirmed");
        state.Save(key,new SalesQuery{Status="all",Page=3});state.Save(focused,new SalesQuery{Status="confirmed",Search="仪器",Page=2});
        Assert.Equal(3,state.Open<SalesQuery>(key).Page);Assert.Equal("仪器",state.Open<SalesQuery>(focused).Search);
        state.Discard(key);Assert.False(state.Contains(focused));Assert.Equal(1,state.Open<SalesQuery>(focused).Page);
    }
}
