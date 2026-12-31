using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

// The invoice snapshot used to be gated by whether a tab appeared at all; these lock the gate to the fold itself.
public sealed class BillingPanelTests
{
    [Fact]
    public async Task Fold_and_invoice_data_disappear_without_the_amount_permission()
    {
        var actor = ActorWith("quotation.view");
        var html = await Draw(actor, "quotation", new(actor.CompanyId, actor.Id), Snapshot("91110108MA01C8XT4Q", "6222020200112345678"), false, null);
        Assert.DoesNotContain("panel-fold", html);
        Assert.DoesNotContain("91110108MA01C8XT4Q", html);
    }

    [Fact]
    public async Task Fold_respects_the_grant_scope()
    {
        var stranger = new Actor(Guid.NewGuid(), Guid.NewGuid(), "test", true, [new Grant("quotation.amount.read", DataScope.Owner)]);
        Assert.DoesNotContain("panel-fold", await Draw(stranger, "quotation", new(stranger.CompanyId, Guid.NewGuid()), Snapshot("TAX", "1109081234567789"), false, null));
        var actor = ActorWith("quotation.amount.read");
        var html = await Draw(actor, "quotation", new(actor.CompanyId, actor.Id), Snapshot("TAX", "1109081234567789"), false, null);
        Assert.Contains("panel-fold", html);
    }

    [Fact]
    public async Task Summary_line_carries_the_account_tail_but_not_the_name_the_header_already_shows()
    {
        var actor = ActorWith("quotation.amount.read");
        var access = new ResourceAccess(actor.CompanyId, actor.Id);
        var same = await Draw(actor, "quotation", access, Snapshot("91110108MA01C8XT4Q", "1109 0812 3456 7789"), false, "示例精密仪器有限公司");
        Assert.Equal("91110108MA01C8XT4Q · 招商银行北京分行中关村支行 · ····7789", Facts(same));
        var branch = await Draw(actor, "quotation", access, Snapshot("91110108MA01C8XT4Q", "12345", "示例精密仪器有限公司分公司"), false, "示例精密仪器有限公司");
        Assert.Contains("分公司", Facts(branch));
    }

    [Fact]
    public async Task Drafts_open_the_fold_and_unsaved_snapshots_offer_to_be_filled()
    {
        var actor = ActorWith("quotation.amount.read");
        var empty = await Draw(actor, "quotation", new(actor.CompanyId, actor.Id), null, true, null);
        Assert.Matches("<details class=\"panel-fold\"[^>]*\\bopen", empty);
        Assert.Contains("点击填写开票资料", empty);
        var historic = await Draw(actor, "quotation", new(actor.CompanyId, actor.Id), Snapshot("TAX", "1234567890"), false, "客户");
        Assert.Contains("<details class=\"panel-fold\">", historic);
    }

    static string Facts(string html)=>Regex.Match(html,"<span class=\"fold-facts\">(.*?)</span>",RegexOptions.Singleline).Groups[1].Value;
    static Actor ActorWith(params string[] permissions) => new(Guid.NewGuid(), Guid.NewGuid(), "test", true, permissions.Select(p => new Grant(p, DataScope.All)).ToArray());
    static BillingSnapshot Snapshot(string taxNo, string account, string name = "示例精密仪器有限公司") => new() { Name = name, TaxNo = taxNo, Bank = "招商银行北京分行中关村支行", Account = account };

    static async Task<string> Draw(Actor actor, string kind, ResourceAccess access, BillingSnapshot? value, bool editable, string? customerName)
    {
        using var text = new UiText(null!, null!, new LanguageNotifications(), new Js(), NullLogger<UiText>.Instance);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js()).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<BillingPanel>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Actor"] = actor, ["Kind"] = kind, ["Access"] = access, ["Value"] = value, ["Editable"] = editable, ["CustomerName"] = customerName
            }));
            return WebUtility.HtmlDecode(root.ToHtmlString());
        });
    }

    sealed class Js : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string id, object?[]? args) => ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string id, CancellationToken token, object?[]? args) => InvokeAsync<T>(id, args);
    }
}
