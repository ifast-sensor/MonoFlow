using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Shared;
using Xunit;
namespace MonoFlow.Tests;
public sealed class FeedbackPresentationTests
{
 [Fact]public async Task Success_uses_the_shared_notice_and_repeated_messages_do_not_restart_it()
 {
  await WithRenderer(async(renderer,notices)=>{
   var events=0;notices.Changed+=()=>events++;
   await renderer.RenderComponentAsync<Feedback>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Success","已保存"}}));
   var notice=notices.Current;Assert.Equal("success",notice!.Kind);
   await renderer.RenderComponentAsync<Feedback>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Success","已保存"}}));
   Assert.Same(notice,notices.Current);Assert.Equal(1,events);
  });
 }
 [Fact]public async Task Dialog_validation_stays_in_the_dialog_without_a_background_notice()
 {
  await WithRenderer(async(renderer,notices)=>{
   var root=await renderer.RenderComponentAsync<InlineFeedback>();
   Assert.Contains("role=\"alert\"",root.ToHtmlString());Assert.Contains("请补充说明",System.Net.WebUtility.HtmlDecode(root.ToHtmlString()));Assert.Null(notices.Current);
  });
 }
 [Fact]public async Task Page_errors_remain_inline_and_publish_a_persistent_error_notice()
 {
  await WithRenderer(async(renderer,notices)=>{
   var root=await renderer.RenderComponentAsync<Feedback>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Error","请补充说明"}}));
   Assert.Contains("role=\"alert\"",root.ToHtmlString());Assert.Equal("error",notices.Current!.Kind);
  });
 }
 [Fact]public async Task Version_context_does_not_require_multiple_tabs()
 {
  await WithRenderer(async(renderer,_)=>{
   RenderFragment tools=b=>b.AddContent(0,"查看版本 R2");
   var root=await renderer.RenderComponentAsync<DocumentTabs>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Tools",tools},{"Items",new[]{new InternalTab("content","内容")}}}));
   Assert.Contains("document-tools",root.ToHtmlString());Assert.Contains("查看版本 R2",System.Net.WebUtility.HtmlDecode(root.ToHtmlString()));
  });
 }
 [Fact]public async Task Next_action_is_inside_the_progress_card()
 {
  await WithRenderer(async(renderer,_)=>{
   RenderFragment actions=b=>{b.OpenElement(0,"button");b.AddContent(1,"批准合同");b.CloseElement();};
   var root=await renderer.RenderComponentAsync<DocumentProgress>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"State",DocumentProgressState.Contract(new Contract{Status="draft"})},{"Actions",actions}}));
   var html=root.ToHtmlString();Assert.True(html.IndexOf("progress-footer")<html.IndexOf("<button"));Assert.True(html.IndexOf("<button")<html.LastIndexOf("</section>"));
  });
 }
 static async Task WithRenderer(Func<HtmlRenderer,OperationNotices,Task> check)
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  var notices=new OperationNotices();await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(notices).AddSingleton<IJSRuntime>(new Js()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);await renderer.Dispatcher.InvokeAsync(()=>check(renderer,notices));
 }
 sealed class InlineFeedback:ComponentBase
 {
  protected override void BuildRenderTree(RenderTreeBuilder b){b.OpenComponent<CascadingValue<bool>>(0);b.AddAttribute(1,"Name","FeedbackInline");b.AddAttribute(2,"Value",true);b.AddAttribute(3,"ChildContent",(RenderFragment)(c=>{c.OpenComponent<Feedback>(0);c.AddAttribute(1,"Error","请补充说明");c.CloseComponent();}));b.CloseComponent();}
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
 }
}
