using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Web;
using MonoFlow.Web.Components.Pages.Settings;
using Xunit;

namespace MonoFlow.Tests;

public sealed class SqlMaintenancePanelTests
{
    [Fact]
    public async Task Preview_renders_rows_and_requires_a_fresh_backup_before_execution()
    {
        var preview = new SqlMaintenancePreview(Guid.NewGuid(), [new(1, SqlMaintenanceKind.Update, "roles", 1)], 1, DateTimeOffset.Now.AddMinutes(-1), DateTimeOffset.Now.AddMinutes(29));
        var service = new FakeSqlFix(preview);
        var js = new Js();
        var notifications = new LanguageNotifications();
        using var text = new UiText(null!, null!, notifications, js, NullLogger<UiText>.Instance);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(js).AddSingleton<ISqlMaintenanceService>(service).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        var backups = new[] { new BackupSet { Id = Guid.NewGuid(), State = "ready", CreatedAt = DateTimeOffset.Now.AddMinutes(-2), CompletedAt = DateTimeOffset.Now } };
        var html = await renderer.Dispatcher.InvokeAsync(async () => WebUtility.HtmlDecode((await renderer.RenderComponentAsync<PreviewingPanel>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Backups"] = backups }))).ToHtmlString()));
        Assert.Contains("预览结果", html);
        Assert.Contains("影响行数", html);
        Assert.Contains("roles", html);
        Assert.Contains("已生成", html);
        Assert.Contains("确认执行数据修复", html);
        Assert.Contains("执行数据修复", html);
        Assert.Contains("disabled", html);
        Assert.Equal(1, service.Previews);
    }

    public sealed class PreviewingPanel : SqlMaintenancePanel
    {
        protected override async Task OnInitializedAsync()
        {
            await base.OnInitializedAsync();
            typeof(SqlMaintenancePanel).GetField("script", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, "UPDATE roles SET name='x' WHERE id='y'");
            await (Task)typeof(SqlMaintenancePanel).GetMethod("Preview", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(this, null)!;
        }
    }

    sealed class FakeSqlFix(SqlMaintenancePreview preview) : ISqlMaintenanceService
    {
        public int Previews;
        public Task<bool> AllowedAsync() => Task.FromResult(true);
        public Task<SqlMaintenancePreview> PreviewAsync(string sql) { Previews++; return Task.FromResult(preview); }
        public Task<SqlMaintenanceRun> ExecuteAsync(Guid previewId, Guid backupId, string confirmation) => throw new InvalidOperationException("Render must not execute");
        public Task<IReadOnlyList<SqlMaintenanceRun>> HistoryAsync(int limit = 20) => Task.FromResult<IReadOnlyList<SqlMaintenanceRun>>([]);
    }

    sealed class Js : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string name, object?[]? args) => ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string name, CancellationToken token, object?[]? args) => InvokeAsync<T>(name, args);
    }
}
