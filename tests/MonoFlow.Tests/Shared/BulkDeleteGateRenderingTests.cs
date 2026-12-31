using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Shared;
using Xunit;
namespace MonoFlow.Tests;

// The toolbar gate is the only thing a user sees before a batch is allowed, and knowledge reaches it through a
// different permission name, so both halves are pinned here without a database.
public sealed class BulkDeleteGateRenderingTests
{
 [Fact] public async Task Toolbar_follows_the_mapped_remove_permission_and_renames_the_knowledge_action()
 {
  var id = Guid.NewGuid();
  var selection = new BulkSelection(); selection.SetPage([new DeleteItem(id, 1)]); selection.Toggle(id, true);
  var knowledge = await Render("knowledge", Actor("knowledge.view", "knowledge.write", "knowledge.remove"), selection);
  Assert.Contains("bulk-toolbar", knowledge); Assert.Contains("移除所选", knowledge); Assert.DoesNotContain("删除所选", knowledge);
  var drafts = await Render("customer", Actor("customer.view", "customer.delete"), selection);
  Assert.Contains("bulk-toolbar", drafts); Assert.Contains("删除所选", drafts); Assert.DoesNotContain("移除所选", drafts);
  // The special permission opens the same button for processed documents, but not for master data.
  Assert.Contains("bulk-toolbar", await Render("contract", Actor("contract.view", DeleteKinds.SpecialDeletePermission), selection));
  Assert.DoesNotContain("bulk-toolbar", await Render("customer", Actor("customer.view", DeleteKinds.SpecialDeletePermission), selection));
  // Nothing is offered when the mapped permission is missing, for either family.
  Assert.DoesNotContain("bulk-toolbar", await Render("knowledge", Actor("knowledge.view", "knowledge.write"), selection));
  Assert.DoesNotContain("bulk-toolbar", await Render("customer", Actor("customer.view", "customer.write"), selection));
  Assert.DoesNotContain("bulk-toolbar", await Render("customer", Actor("customer.view", "customer.delete"), Empty()));
 }
 [Fact] public async Task Customer_communication_cleanup_reuses_customer_permissions()
 {
  var selection=Empty();selection.ToggleAll(true);
  Assert.Contains("bulk-toolbar",await Render("customer_activity",Actor("customer.view","customer.write"),selection));
  Assert.DoesNotContain("bulk-toolbar",await Render("customer_activity",Actor("customer.view"),selection));
 }
 // The loan ledger joins the same batch flow but under its own delete permission, so the checkbox column must
  // not appear for accounts that may only view or return the register.
 [Fact] public async Task Loan_batch_delete_requires_its_own_delete_permission()
 {
  var selection=Empty();selection.ToggleAll(true);
  Assert.Contains("删除所选",await Render("loan",Actor("loan.view","loan.delete"),selection));
  Assert.Contains("删除所选",await Render("loan",Actor("loan.view",DeleteKinds.SpecialDeletePermission),selection));
  Assert.DoesNotContain("bulk-toolbar",await Render("loan",Actor("loan.view","loan.write","loan.return"),selection));
 }
 static BulkSelection Empty() { var s = new BulkSelection(); s.SetPage([new DeleteItem(Guid.NewGuid(), 1)]); return s; }
 static Actor Actor(params string[] permissions) => new(Guid.NewGuid(), Guid.NewGuid(), "验收用户", true,
  permissions.Select(p => new Grant(p, DataScope.All)).ToList());
 static async Task<string> Render(string kind, Actor actor, BulkSelection selection)
 {
  using var text = new UiText(null!, null!, new LanguageNotifications(), new Js(), NullLogger<UiText>.Instance);
  await using var services = new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js())
   .AddSingleton(new OperationNotices()).AddSingleton(new WorkspaceService(null!, null!)).BuildServiceProvider();
  await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
  return await renderer.Dispatcher.InvokeAsync(async () => System.Net.WebUtility.HtmlDecode(
   (await renderer.RenderComponentAsync<ListDeleteActions>(ParameterView.FromDictionary(new Dictionary<string, object?>
    { { "Kind", kind }, { "Actor", actor }, { "Selection", selection }, { "ReasonLabel", kind == "knowledge" ? "移除原因" : null } }))).ToHtmlString()));
 }
 sealed class Js : IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken token, object?[]? args) => InvokeAsync<T>(identifier, args);
 }
}
