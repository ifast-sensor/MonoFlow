using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Agent;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
 [Fact]
 public async Task Deferred_history_panel_reuses_expansion_and_discards_a_stale_authorization_result()
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddSingleton(text).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  await renderer.Dispatcher.InvokeAsync(async()=>{
   AgentEventPanel panel=null!;
   var calls=0;
   var delayed=new TaskCompletionSource<AgentEventDetails>(TaskCreationOptions.RunContinuationsAsynchronously);
   var detail=new AgentEventDetails([Event(Turn("ready"),1,"reasoning","private thought")],new HashSet<string>());
   Task<AgentEventDetails> Load(AgentEventPart part){
    Assert.Equal(AgentEventPart.Thoughts,part);
    return ++calls switch {1=>Task.FromResult(detail),2=>delayed.Task,_=>Task.FromException<AgentEventDetails>(new RuleViolation("权限已变化"))};
   }
   RenderFragment<AgentEventPanel> capture=component=>builder=>{panel=component;};
   ParameterView Parameters(string revision)=>ParameterView.FromDictionary(new Dictionary<string,object?>{
    ["Part"]=AgentEventPart.Thoughts,["Revision"]=revision,["Load"]=(Func<AgentEventPart,Task<AgentEventDetails>>)Load,["ChildContent"]=capture
   });
   await renderer.RenderComponentAsync<AgentEventPanel>(Parameters("initial"));
   Assert.Equal(0,calls);Assert.False(panel.ShowBody);
   await panel.Toggle();Assert.Same(detail,panel.Details);Assert.True(panel.ShowBody);
   await panel.Toggle();Assert.False(panel.ShowBody);
   await panel.Toggle();Assert.Equal(1,calls);
   var stale=panel.SetParametersAsync(Parameters("changed"));
   Assert.False(panel.ShowBody);Assert.Null(panel.Details);
   await panel.SetParametersAsync(Parameters("revoked"));delayed.SetResult(detail);await stale;
   Assert.False(panel.ShowBody);Assert.Null(panel.Details);Assert.Equal("权限已变化",panel.Error);
  });
 }
}
