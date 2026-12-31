using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

// The drawer is hosted by MainLayout and must never echo a credential back, so the rendered markup is the
// boundary worth pinning: three masked fields, no plaintext input, and no logout post until a change commits.
public sealed class PasswordDrawerRenderingTests
{
 [Fact] public async Task Drawer_renders_three_masked_fields_and_holds_the_logout_form_until_success()
 {
  using var text = new UiText(null!, null!, new LanguageNotifications(), new Js(), NullLogger<UiText>.Instance);
  await using var services = new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js())
   .AddSingleton(new OperationNotices()).AddSingleton(new WorkspaceService(null!, null!)).BuildServiceProvider();
  await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
  await renderer.Dispatcher.InvokeAsync(async () => {
   var html = System.Net.WebUtility.HtmlDecode((await renderer.RenderComponentAsync<PasswordDrawer>(ParameterView.Empty)).ToHtmlString());
   Assert.Contains("修改登录密码", html);
   Assert.Contains("当前密码", html); Assert.Contains("新密码（至少 12 位）", html); Assert.Contains("确认新密码", html);
   Assert.Equal(3, Occurrences(html, "type=\"password\""));
   Assert.DoesNotContain("type=\"text\"", html); Assert.DoesNotContain("readonly", html);
   Assert.Contains("autocomplete=\"current-password\"", html);
   Assert.Equal(2, Occurrences(html, "autocomplete=\"new-password\""));
   Assert.Equal(3, Occurrences(html, "maxlength=\"128\""));
   Assert.Contains("保存后当前登录会立即失效，需要用新密码重新登录。", html);
   Assert.Contains("form=\"password-editor\"", html); Assert.Contains("保存新密码", html);
   Assert.DoesNotContain("/auth/logout", html); Assert.DoesNotContain("密码已修改", html);
  });
 }
 static int Occurrences(string text, string value)
 {
  var count = 0; for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal)) count++;
  return count;
 }
 sealed class Js : IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => InvokeAsync<T>(identifier, args);
 }
}
