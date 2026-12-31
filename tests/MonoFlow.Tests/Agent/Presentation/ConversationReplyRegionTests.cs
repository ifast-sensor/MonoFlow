using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ConversationReplyRegionTests
{
 public sealed class State
 {
  public int PageRenders;
  public readonly int[] ReplyRenders=new int[21];
  public readonly ConversationReplyRegion[] Regions=new ConversationReplyRegion[21];
  public string Text="initial";
 }
 public sealed class Chat:ComponentBase
 {
  [Parameter]public State Value{get;set;}=null!;
  protected override void BuildRenderTree(RenderTreeBuilder builder)
  {
   Value.PageRenders++;
   for(var i=0;i<21;i++)
   {
    var index=i;
    builder.OpenComponent<ConversationReplyRegion>(0);builder.SetKey(index);
    builder.AddAttribute(1,"ChildContent",(RenderFragment)(reply=>{Value.ReplyRenders[index]++;reply.AddContent(0,index==20?Value.Text:"history-"+index);}));
    builder.AddComponentReferenceCapture(2,component=>Value.Regions[index]=(ConversationReplyRegion)component);builder.CloseComponent();
   }
  }
 }
 [Theory][InlineData(1)][InlineData(3)][InlineData(5)]
 public async Task Streaming_renders_only_the_active_reply_for_each_viewer(int viewers)
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var states=Enumerable.Range(0,viewers).Select(_=>new State()).ToArray();
  await renderer.Dispatcher.InvokeAsync(async()=>{
   foreach(var state in states)await renderer.RenderComponentAsync<Chat>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Value",state}}));
   for(var frame=0;frame<20;frame++)foreach(var state in states){state.Text="delta-"+frame;state.Regions[20].Refresh();}
  });
  foreach(var state in states){Assert.Equal(1,state.PageRenders);Assert.All(state.ReplyRenders.Take(20),n=>Assert.Equal(1,n));Assert.Equal(21,state.ReplyRenders[20]);}
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
 }
}
