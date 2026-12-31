using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class DocumentTabTests
{
    [Theory]
    [InlineData("quotation", 3)]
    [InlineData("order", 5)]
    [InlineData("contract", 5)]
    [InlineData("shipment", 3)]
    public void Complete_documents_share_a_consistent_content_first_layout(string kind, int count)
    {
        var actor = ActorWith(kind+".view",kind+".amount.read",kind+".attachment.read","order.view");
        var tabs = DocumentSections.For(actor,(kind=="shipment"?ResourceAuthorization.ForShipmentSource("direct",new(actor.CompanyId,actor.Id)):ResourceAuthorization.For(kind,new(actor.CompanyId,actor.Id))));
        Assert.Equal(count,tabs.Count);
        Assert.Equal(kind+"-content",tabs[0].Path);
        Assert.Equal(kind+"-files",tabs[^1].Path);
        Assert.Equal(kind=="shipment"?"签收与记录":"协作与任务",tabs.Single(t=>t.Path==kind+"-activity").Label);
        Assert.Equal(tabs.Count,tabs.Select(t=>t.PanelId).Distinct().Count());
    }

    [Theory]
    [InlineData("quotation", 2)]
    [InlineData("order", 3)]
    [InlineData("contract", 2)]
    public void Amount_restricted_users_do_not_get_billing_payment_or_commercial_attachment_tabs(string kind,int count)
    {
        var actor = ActorWith(kind+".view",kind+".attachment.read");
        var tabs = DocumentSections.For(actor,(kind=="shipment"?ResourceAuthorization.ForShipmentSource("direct",new(actor.CompanyId,actor.Id)):ResourceAuthorization.For(kind,new(actor.CompanyId,actor.Id))));
        Assert.Equal(count,tabs.Count);
        Assert.DoesNotContain(tabs,t=>t.Path.EndsWith("-billing")||t.Path.EndsWith("-payments")||t.Path.EndsWith("-files"));
    }

    [Fact]
    public void Warehouse_users_can_read_and_print_shipping_files_without_order_permissions()
    {
        var actor = ActorWith("shipment.view","shipment.attachment.read");
        var access = new ResourceAccess(actor.CompanyId,actor.Id);
        Assert.Contains(DocumentSections.For(actor,ResourceAuthorization.ForShipmentSource("direct",access)),t=>t.Path=="shipment-files");
        var printer = ActorWith("template.use","shipment.view","shipment.print");
        Assert.Contains(DocumentSections.For(printer,ResourceAuthorization.ForShipmentSource("direct",new(printer.CompanyId,printer.Id))),t=>t.Path=="shipment-files");
        var allowed = ActorWith("template.use","shipment.view","shipment.print","order.view");
        Assert.Contains(DocumentSections.For(allowed,ResourceAuthorization.ForShipmentSource("direct",new(allowed.CompanyId,allowed.Id))),t=>t.Path=="shipment-files");
    }

    [Fact]
    public void Financial_tabs_respect_the_specific_document_scope()
    {
        var actor = new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,[new("contract.amount.read",DataScope.Owner),new("contract.attachment.read",DataScope.All)]);
        Assert.DoesNotContain(DocumentSections.For(actor,ResourceAuthorization.For("contract",new(actor.CompanyId,Guid.NewGuid()))),t=>t.Path is "contract-billing" or "contract-payments" or "contract-invoices" or "contract-files");
    }

    [Fact]
    public async Task Switching_tabs_lazily_opens_sections_and_keeps_the_same_editor_and_unsaved_value()
    {
        using var text = new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services,NullLoggerFactory.Instance);
        var state = new TabState();
        await renderer.Dispatcher.InvokeAsync(async()=>
        {
            var root = await renderer.RenderComponentAsync<TabHost>(ParameterView.FromDictionary(new Dictionary<string,object?> { ["State"] = state }));
            string Html() => WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.DoesNotContain("billing-editor",Html());
            state.Select!("billing");
            Assert.Contains("billing-editor",Html());
            Assert.Equal(1,state.EditorCount);
            state.Value = "unsaved billing";
            state.Select("content");
            state.Select("billing");
            Assert.Equal(1,state.EditorCount);
            Assert.Contains("unsaved billing",Html());
            Assert.Contains("aria-selected=\"true\"",Html());
            Assert.Contains("role=\"tabpanel\"",Html());
        });
    }

    public sealed class TabState { public Action<string>? Select; public int EditorCount; public string Value = "original"; }
    public sealed class TabHost : ComponentBase
    {
        [Parameter] public TabState State { get; set; } = default!;
        string selected = "content";
        protected override void OnInitialized() => State.Select = value=> { selected=value; StateHasChanged(); };
        protected override void BuildRenderTree(RenderTreeBuilder b)
        {
            b.OpenComponent<DocumentTabs>(0);
            b.AddAttribute(1,"Items",new InternalTab[] { new("content","报价内容"),new("billing","开票信息") });
            b.AddAttribute(2,"Selected",selected);
            b.AddAttribute(3,"ChildContent",(RenderFragment)(p=>
            {
                p.OpenComponent<DocumentTabPanel>(0);p.AddAttribute(1,"Name","content");p.AddAttribute(2,"ChildContent",(RenderFragment)(c=>c.AddContent(0,"content")));p.CloseComponent();
                p.OpenComponent<DocumentTabPanel>(3);p.AddAttribute(4,"Name","billing");p.AddAttribute(5,"ChildContent",(RenderFragment)(c=>{c.OpenComponent<EditorProbe>(0);c.AddAttribute(1,"State",State);c.CloseComponent();}));p.CloseComponent();
            }));
            b.CloseComponent();
        }
    }
    public sealed class EditorProbe : ComponentBase
    {
        [Parameter] public TabState State { get; set; } = default!;
        protected override void OnInitialized() => State.EditorCount++;
        protected override void BuildRenderTree(RenderTreeBuilder b) => b.AddContent(0,"billing-editor:"+State.Value);
    }
    static Actor ActorWith(params string[] permissions) => new(Guid.NewGuid(),Guid.NewGuid(),"test",true,permissions.Select(p=>new Grant(p,DataScope.All)).ToArray());
    sealed class Js : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
    }
}
