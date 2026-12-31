using System.Linq.Expressions;
using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Web;
using MonoFlow.Web.Components.Shared;
using Xunit;

namespace MonoFlow.Tests;

public sealed class DateInputTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_and_reset_dates_keep_native_binding_inside_and_outside_forms(bool inForm)
    {
        using var text = new UiText(null!, null!, new LanguageNotifications(), new Js(), NullLogger<UiText>.Instance);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(text).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        var state = new State { InForm = inForm };
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<Host>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["State"] = state }));
            string Html() => WebUtility.HtmlDecode(root.ToHtmlString());
            Assert.Contains("选择日期", Html());
            Assert.Contains("data-empty=\"true\"", Html());
            Assert.Contains("type=\"date\"", Html());
            Assert.Contains("aria-label=\"业务日期\"", Html());
            Assert.Contains("max=\"2026-12-31\"", Html());
            state.Set!(new DateOnly(2026, 10, 12));
            Assert.Contains("value=\"2026-10-12\"", Html());
            Assert.Contains(">2026-10-12</span>", Html());
            Assert.Contains("data-empty=\"false\"", Html());
            state.Set(null);
            Assert.Contains("选择日期", Html());
            Assert.DoesNotContain("2026-10-12", Html());
        });
    }

    public sealed class State { public bool InForm; public DateOnly? Date; public Action<DateOnly?>? Set; }
    public sealed class Host : ComponentBase
    {
        [Parameter] public State State { get; set; } = null!;
        protected override void OnInitialized() => State.Set = date => { State.Date = date; StateHasChanged(); };
        protected override void BuildRenderTree(RenderTreeBuilder b)
        {
            if (State.InForm)
            {
                b.OpenComponent<EditForm>(0);
                b.AddAttribute(1, "Model", State);
                b.AddAttribute(2, "ChildContent", (RenderFragment<EditContext>)(_ => Input));
                b.CloseComponent();
            }
            else b.AddContent(3, Input);
        }
        RenderFragment Input => b =>
        {
            b.OpenComponent<DateInput<DateOnly?>>(0);
            b.AddAttribute(1, "Value", State.Date);
            b.AddAttribute(2, "ValueChanged", EventCallback.Factory.Create<DateOnly?>(this, date => State.Date = date));
            b.AddAttribute(3, "ValueExpression", (Expression<Func<DateOnly?>>)(() => State.Date));
            b.AddAttribute(4, "aria-label", "业务日期");
            b.AddAttribute(5, "max", "2026-12-31");
            b.CloseComponent();
        };
    }
    sealed class Js : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string id, object?[]? args) => ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string id, CancellationToken token, object?[]? args) => InvokeAsync<T>(id, args);
    }
}
