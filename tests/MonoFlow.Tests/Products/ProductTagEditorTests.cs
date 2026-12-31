using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
#pragma warning disable BL0006
public sealed class ProductTagEditorTests
{
 [Fact]public async Task Draft_is_committed_on_save_with_mixed_separators_and_case_insensitive_deduplication()
 {
  await using var h=new Harness();var editor=await h.Mount(["标准版"]);
  await h.Input(editor,"专家版，现场监测;标准版,OEM,oem");Assert.True(editor.HasPendingText);Assert.Equal(new[]{"标准版"},h.Value);
  Assert.True(await h.Dispatcher.InvokeAsync(editor.CommitAsync));Assert.Equal(new[]{"标准版","专家版","现场监测","OEM"},h.Value);Assert.False(editor.HasPendingText);
 }
 [Fact]public async Task Invalid_draft_is_not_lost_or_saved_and_can_be_corrected()
 {
  await using var h=new Harness();var editor=await h.Mount(Enumerable.Range(0,12).Select(i=>$"Tag {i}").ToArray());
  await h.Input(editor,"extra");Assert.False(await h.Dispatcher.InvokeAsync(editor.CommitAsync));Assert.True(editor.HasPendingText);Assert.Equal(12,h.Value.Length);
  await h.Input(editor,"Tag 1");Assert.True(await h.Dispatcher.InvokeAsync(editor.CommitAsync));Assert.Equal(12,h.Value.Length);
  await h.Input(editor,new string('a',101));Assert.False(await h.Dispatcher.InvokeAsync(editor.CommitAsync));Assert.Equal(12,h.Value.Length);
 }
 sealed class Harness:Renderer
 {
  readonly ServiceProvider services;public string[] Value=[];public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
  public Harness():this(Services()){}Harness(ServiceProvider provider):base(provider,NullLoggerFactory.Instance){services=provider;}
  static ServiceProvider Services(){var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);return new ServiceCollection().AddSingleton(text).BuildServiceProvider();}
  public Task<ProductTagEditor> Mount(string[] tags)=>Dispatcher.InvokeAsync(async()=>{Value=tags;var c=(ProductTagEditor)InstantiateComponent(typeof(ProductTagEditor));var id=AssignRootComponentId(c);await RenderRootComponentAsync(id,ParameterView.FromDictionary(new Dictionary<string,object?>{{"Value",tags},{"ValueChanged",EventCallback.Factory.Create<string[]>(this,v=>Value=v)}}));return c;});
  public Task Input(ProductTagEditor editor,string text)=>Dispatcher.InvokeAsync(()=>typeof(ProductTagEditor).GetMethod("Input",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(editor,[new ChangeEventArgs{Value=text}]));
  protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Task.CompletedTask;
  protected override void HandleException(Exception exception)=>throw new InvalidOperationException("Component render failed",exception);
  public new async ValueTask DisposeAsync(){await Dispatcher.InvokeAsync(()=>base.Dispose());await services.DisposeAsync();}
 }
 sealed class Js:IJSRuntime{public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);}
}
#pragma warning restore BL0006
