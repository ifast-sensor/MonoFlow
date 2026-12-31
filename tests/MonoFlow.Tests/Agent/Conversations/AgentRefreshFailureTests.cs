using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Pages.Agent;
using Xunit;

namespace MonoFlow.Tests;
#pragma warning disable BL0006 // Minimal renderer hosts the page state machine without its visual tree.

public sealed partial class AgentConversationTests
{
 sealed class RefreshFaults(IUnitOfWork inner):IUnitOfWork
 {
  public int Remaining,Attempts,SerializableReads;
  public string Code="data_conflict";
  public Task<T> QueryAsync<T>(Func<IWorkspace,Task<T>> action){Attempts++;if(Remaining-->0)throw new RuleViolation("测试读取失败",Code);return inner.QueryAsync(action);}
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action){SerializableReads++;return inner.RunAsync(action);}
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)
  {
   Attempts++;
   if(Remaining-->0)throw new RuleViolation("测试读取失败",Code);
   return inner.RunBusinessAsync(action);
  }
 }
 sealed class RefreshProbePage:Xiaoyi
 {
  public RefreshRenderer Renderer{get;}
  bool closed;
  public RefreshProbePage(){Renderer=new();Renderer.Attach(this);}
  protected override void BuildRenderTree(RenderTreeBuilder builder){}
  protected override Task OnAfterRenderAsync(bool firstRender)=>Task.CompletedTask;
  public override void Dispose(){if(closed)return;closed=true;base.Dispose();Renderer.Dispose();}
 }
 sealed class RefreshRenderer():Renderer(new ServiceCollection().BuildServiceProvider(),NullLoggerFactory.Instance)
 {
  public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
  public void Attach(IComponent component)=>AssignRootComponentId(component);
  protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Task.CompletedTask;
  protected override void HandleException(Exception error)=>throw error;
 }
 const BindingFlags PageMembers=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
 static void SetPage(Xiaoyi page,string name,object? value)
 {if(typeof(Xiaoyi).GetField(name,PageMembers) is {} field)field.SetValue(page,value);else typeof(Xiaoyi).GetProperty(name,PageMembers)!.SetValue(page,value);}
 static T PageValue<T>(Xiaoyi page,string name)=>(T)typeof(Xiaoyi).GetField(name,PageMembers)!.GetValue(page)!;
 static Task<bool> RefreshPage(Xiaoyi page,bool navigation=false)=>((RefreshProbePage)page).Renderer.Dispatcher.InvokeAsync(()=>(Task<bool>)typeof(Xiaoyi).GetMethod("RefreshConversation",PageMembers)!.Invoke(page,[navigation,false])!);
 static Xiaoyi RefreshPageProbe(AgentService agent,AgentConversationView view)
 {
  var page=new RefreshProbePage();SetPage(page,"Connection",new CircuitConnectionState());SetPage(page,"Outbox",new ConversationOutbox());SetPage(page,"Id",view.Conversation.Id);SetPage(page,"Agent",agent);SetPage(page,"view",view);SetPage(page,"allowed",true);
  SetPage(page,"Locale",new UiText(null!,null!,new LanguageNotifications(),null!,NullLogger<UiText>.Instance));
  SetPage(page,"Runs",new AgentRunService(null!,NullLogger<AgentRunService>.Instance));SetPage(page,"Logger",NullLogger<Xiaoyi>.Instance);return page;
 }
 [PostgreSqlFact]public Task Reconnect_refresh_bypasses_cached_view_retries_after_failure_and_preserves_draft_and_inflight_action()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var faults=new RefreshFaults(f.Db);var agent=new AgentService(new FixedUser(f.User),faults,f.Model);
  var view=await agent.GetAsync(chat,new(Limit:10,DeferHistory:true),recoverExpired:false);Assert.Same(view,await agent.RefreshAsync(chat,view,new(Limit:10,DeferHistory:true),recoverExpired:false));using var page=RefreshPageProbe(agent,view);var connection=new CircuitConnectionState();SetPage(page,"Connection",connection);
  SetPage(page,"message","尚未发送的新草稿");SetPage(page,"busy",true);var confirming=Guid.NewGuid();SetPage(page,"confirmingProposal",confirming);
  await RefreshPage(page);Assert.Same(view,PageValue<AgentConversationView>(page,"view"));
  await connection.OnConnectionUpAsync(null!,default);faults.Remaining=3;await RefreshPage(page);
  Assert.Same(view,PageValue<AgentConversationView>(page,"view"));Assert.Equal(0,PageValue<long>(page,"connectionRevision"));
  faults.Remaining=0;Assert.True(await RefreshPage(page));Assert.NotSame(view,PageValue<AgentConversationView>(page,"view"));Assert.Equal(connection.Revision,PageValue<long>(page,"connectionRevision"));
  Assert.Equal("尚未发送的新草稿",PageValue<string>(page,"message"));Assert.True(PageValue<bool>(page,"busy"));Assert.Equal(confirming,PageValue<Guid?>(page,"confirmingProposal"));
  var refreshed=PageValue<AgentConversationView>(page,"view");await RefreshPage(page);Assert.Same(refreshed,PageValue<AgentConversationView>(page,"view"));
  await connection.OnConnectionUpAsync(null!,default);Assert.True(await RefreshPage(page));Assert.NotSame(refreshed,PageValue<AgentConversationView>(page,"view"));
  Assert.Empty((await f.Agent.GetAsync(chat)).Turns);Assert.Empty((await f.Agent.GetAsync(chat)).Proposals);
 });
 [PostgreSqlFact]public Task Refresh_retries_short_conflicts_and_uses_queries_for_navigation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var faults=new RefreshFaults(f.Db);
  var agent=new AgentService(new FixedUser(f.User),faults,f.Model);var view=await agent.GetAsync(chat,new(),recoverExpired:false);
  using var page=RefreshPageProbe(agent,view);faults.Attempts=0;faults.Remaining=1;
  await RefreshPage(page,true);
  Assert.True(faults.Attempts>=5);Assert.Equal(0,faults.SerializableReads);
  Assert.NotNull(PageValue<AgentConversationView?>(page,"view"));Assert.Null(PageValue<string?>(page,"error"));Assert.Equal(0,PageValue<int>(page,"refreshFailures"));
 });
 [PostgreSqlFact]public Task Refresh_preserves_content_during_conflicts_recovers_then_clears_on_access_denial()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var faults=new RefreshFaults(f.Db);var agent=new AgentService(new FixedUser(f.User),faults,f.Model);
  var view=await agent.GetAsync(chat,new(),recoverExpired:false);using var page=RefreshPageProbe(agent,view);
  for(var poll=1;poll<=3;poll++){
   faults.Remaining=3;faults.Attempts=0;Assert.Equal(poll==3,await RefreshPage(page));Assert.Equal(3,faults.Attempts);
   Assert.Same(view,PageValue<AgentConversationView>(page,"view"));Assert.Null(PageValue<string?>(page,"error"));Assert.Equal(poll,PageValue<int>(page,"refreshFailures"));
  }
  faults.Remaining=0;Assert.True(await RefreshPage(page));Assert.Equal(0,PageValue<int>(page,"refreshFailures"));Assert.NotNull(PageValue<AgentConversationView?>(page,"view"));
  faults.Remaining=3;faults.Attempts=0;faults.Code="access_denied";await RefreshPage(page);
  Assert.Equal(1,faults.Attempts);Assert.Null(PageValue<AgentConversationView?>(page,"view"));Assert.NotNull(PageValue<string?>(page,"error"));
 });
 [PostgreSqlFact]public Task Refresh_maintenance_is_not_retried_immediately_and_first_load_can_recover()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var faults=new RefreshFaults(f.Db);var agent=new AgentService(new FixedUser(f.User),faults,f.Model);
  var view=await agent.GetAsync(chat,new(),recoverExpired:false);using var page=RefreshPageProbe(agent,view);
  SetPage(page,"allowed",false);SetPage(page,"view",null);faults.Code="maintenance_busy";faults.Remaining=1;faults.Attempts=0;
  await RefreshPage(page);Assert.Equal(1,faults.Attempts);Assert.Null(PageValue<string?>(page,"error"));
  faults.Remaining=0;await RefreshPage(page);Assert.True(PageValue<bool>(page,"allowed"));Assert.NotNull(PageValue<AgentConversationView?>(page,"view"));Assert.Equal(0,PageValue<int>(page,"refreshFailures"));
 });
}
