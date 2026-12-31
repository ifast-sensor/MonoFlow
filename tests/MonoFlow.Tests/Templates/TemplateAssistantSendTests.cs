using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class TemplateAssistantSendTests
{
 [Fact]
 public async Task Applied_draft_allows_typing_and_failed_save_keeps_message_without_starting_model()
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddTestWebAssets().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new Js())
   .AddSingleton<NavigationManager>(new Navigation()).AddSingleton(new WorkspaceDrafts()).AddSingleton(new ConversationOutbox()).AddSingleton<IImageOptimizer,MonoFlow.Infrastructure.ImageOptimizer>().AddSingleton(new ConversationAttachmentService(null!,null!))
   .AddSingleton(new CircuitUser(null!,null!)).AddSingleton(new AgentRunService(null!,NullLogger<AgentRunService>.Instance)).AddSingleton(new AgentService(null!,null!,null!)).AddSingleton(new TemplateConversationService(null!,null!)).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  await renderer.Dispatcher.InvokeAsync(async()=>{
   Probe? component=null;var saves=0;var running=false;
   var root=await renderer.RenderComponentAsync<Probe>(ParameterView.FromDictionary(new Dictionary<string,object?>{
    {"Capture",(Action<Probe>)(value=>component=value)},{"Structure",new TemplateStructure()},{"Mapping",new TemplateMapping()},
    {"DraftDirty",true},{"SaveDraft",(Func<Task<bool>>)(()=>{saves++;return Task.FromResult(false);})},
    {"BusyChanged",EventCallback.Factory.Create<bool>(this,value=>running=value)}
   }));
   var html=System.Net.WebUtility.HtmlDecode(root.ToHtmlString());
   Assert.Contains(text["发送消息或快捷请求前会自动保存校对草稿，小易将使用最新内容。"],html);Assert.Contains("composer-send",html);Assert.Contains("确认方式",html);
   Assert.DoesNotContain("disabled",html[html.IndexOf("<textarea",StringComparison.Ordinal)..html.IndexOf("</textarea>",StringComparison.Ordinal)]);
   var sendButton=html[html.IndexOf("data-conversation-send",StringComparison.Ordinal)..];
   Assert.DoesNotContain("disabled",sendButton[..sendButton.IndexOf('>')]);
   await component!.SendMessage();
   Assert.Equal(1,saves);Assert.False(running);Assert.Equal("继续整理",component.Input);
   Assert.Contains(text["草稿未保存，消息尚未发送。请检查校对内容后重试。"],System.Net.WebUtility.HtmlDecode(root.ToHtmlString()));
  });
 }
 public sealed class Probe:TemplateAssistant
 {
  const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
  [Parameter]public Action<Probe> Capture{get;set;}=null!;
  protected override void OnInitialized(){base.OnInitialized();typeof(TemplateAssistant).GetField("input",Private)!.SetValue(this,"继续整理");Capture(this);}
  protected override Task OnParametersSetAsync()=>Task.CompletedTask;
  public string Input=>(string)typeof(TemplateAssistant).GetField("input",Private)!.GetValue(this)!;
  public async Task SendMessage(){await (Task)typeof(TemplateAssistant).GetMethod("Send",Private)!.Invoke(this,new object?[]{null,true})!;StateHasChanged();}
 }
 sealed class Navigation:NavigationManager{public Navigation()=>Initialize("http://localhost/","http://localhost/templates/test");}
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(id=="import"?(T)(object)new RenderingAssets.UnsupportedModule():default(T)!);
  public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
 }
}
