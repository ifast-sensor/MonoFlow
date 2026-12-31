using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Layout;
using Xunit;
namespace MonoFlow.Tests;

public sealed class MainLayoutResilienceTests
{
 [Theory][InlineData("timeout")][InlineData("data_conflict")][InlineData("maintenance_busy")]
 public async Task Transient_permission_refresh_failure_keeps_the_layout_alive_and_offers_retry(string code)
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  var layout=new MainLayout();
  Set(layout,"Service",new WorkspaceService(new FixedUser(Guid.NewGuid()),new ThrowingUnit(code=="timeout"?new TimeoutException("simulated"):new RuleViolation("temporary",code))));
  Set(layout,"Tabs",new WorkspaceTabs());
  Set(layout,"Drafts",new WorkspaceDrafts());
  Set(layout,"ListState",new WorkspaceListState());
  var navigation=new Navigation();Set(layout,"Navigation",navigation);
  Set(layout,"JS",new Js());
  Set(layout,"Logger",NullLogger<MainLayout>.Instance);
  Set(layout,"T",text);
  var lifecycle=typeof(MainLayout).GetMethod("OnInitializedAsync",BindingFlags.Instance|BindingFlags.NonPublic)!;
  await (Task)lifecycle.Invoke(layout,null)!;
  var notice=(string?)typeof(MainLayout).GetField("accessNotice",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(layout);
  Assert.Equal("暂时无法读取登录信息，请重试。",notice);
  Assert.False(navigation.Redirected);
 }
 [Fact]public async Task Successful_actor_refresh_during_initialization_does_not_need_js_interop()
 {
  var company=Guid.NewGuid();var user=Guid.NewGuid();var actor=new Actor(user,company,"test",true,[]);
  var workspace=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
  ((AgentOptionalReadToolTests.ReadWorkspace)workspace).Read=(name,_)=>name=="ActorAsync"?Task.FromResult(actor):throw new NotSupportedException(name);
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  var layout=new MainLayout();
  Set(layout,"Service",new WorkspaceService(new FixedUser(user),new FakeUnit(workspace)));
  Set(layout,"Tabs",new WorkspaceTabs());
  Set(layout,"Drafts",new WorkspaceDrafts());
  Set(layout,"ListState",new WorkspaceListState());
  Set(layout,"Navigation",new Navigation());
  Set(layout,"JS",new Js());
  Set(layout,"Logger",NullLogger<MainLayout>.Instance);
  Set(layout,"T",text);
  var lifecycle=typeof(MainLayout).GetMethod("OnInitializedAsync",BindingFlags.Instance|BindingFlags.NonPublic)!;
  await (Task)lifecycle.Invoke(layout,null)!;
  Assert.Equal(company,((Actor?)typeof(MainLayout).GetField("actor",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(layout))?.CompanyId);
  Assert.Null(typeof(MainLayout).GetField("accessNotice",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(layout));
 }
 static void Set(MainLayout layout,string name,object value)
 {
  var property=typeof(MainLayout).GetProperty(name,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)
   ??throw new InvalidOperationException("Missing injected property "+name);
  property.SetValue(layout,value);
 }
 sealed class ThrowingUnit(Exception failure):IUnitOfWork
 {
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>Task.FromException<T>(failure);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>Task.FromException<T>(failure);
 }
 sealed class FakeUnit(IWorkspace db):IUnitOfWork
 {
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);
 }
 sealed class Navigation:NavigationManager
 {
  public bool Redirected;
  public Navigation()=>Initialize("http://localhost/","http://localhost/");
  protected override void NavigateToCore(string uri,bool forceLoad){Redirected=true;}
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string name,object?[]? args)=>ValueTask.FromResult(name=="monoTabs.read"?(T)(object)Array.Empty<string>():default(T)!);
  public ValueTask<T> InvokeAsync<T>(string name,CancellationToken token,object?[]? args)=>InvokeAsync<T>(name,args);
 }
}
