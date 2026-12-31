using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Sales;
using Xunit;
namespace MonoFlow.Tests;

#pragma warning disable BL0006
public sealed class SalesLineEditorTests
{
 [Theory][InlineData("inclusive")][InlineData("exclusive")]
 public async Task Adding_a_line_renders_prices_and_switching_basis_keeps_field_binding_and_amounts(string basis)
 {
  await using var h=new Harness();await h.Show(basis);Assert.Empty(await h.Prices());
  var line=new QuoteLineInput{UnitPrice=100,TaxRate=13,SpecificationId=Guid.NewGuid(),SpecificationVersion=1};h.Lines.Add(line);await h.Show(basis);
  var price=Assert.Single(await h.Prices());Assert.Equal(basis=="inclusive"?113m:100m,price.Value);
  var field=FieldIdentifier.Create(price.ValueExpression!);Assert.Same(line,field.Model);Assert.Equal(basis=="inclusive"?nameof(line.GrossUnitPrice):nameof(line.ExclusiveUnitPrice),field.FieldName);
  await h.Edit(price,226m);Assert.Equal(basis=="inclusive"?200m:226m,line.UnitPrice);
  var before=(line.UnitPrice,line.GrossUnitPrice);var other=basis=="inclusive"?"exclusive":"inclusive";await h.Show(other);
  var switched=Assert.Single(await h.Prices());Assert.NotSame(price,switched);Assert.Equal(before,(line.UnitPrice,line.GrossUnitPrice));
  Assert.Equal(other=="inclusive"?nameof(line.GrossUnitPrice):nameof(line.ExclusiveUnitPrice),FieldIdentifier.Create(switched.ValueExpression!).FieldName);
  h.Lines.Add(new(){UnitPrice=10,TaxRate=0});await h.Show(other);Assert.Equal(2,(await h.Prices()).Count);
 }
 [Fact]public async Task Unknown_tax_and_read_only_price_render_without_inventing_a_price()
 {
  await using var h=new Harness();h.Lines.Add(new(){UnitPrice=100,TaxRate=null});await h.Show("inclusive",false);
  var price=Assert.Single(await h.Prices());Assert.Null(price.Value);Assert.True((bool)price.AdditionalAttributes!["disabled"]);
 }
 sealed class Host:ComponentBase
 {
  [Parameter]public List<QuoteLineInput> Lines{get;set;}=[];
  [Parameter]public string Basis{get;set;}="inclusive";
  [Parameter]public bool Override{get;set;}=true;
  protected override void BuildRenderTree(RenderTreeBuilder b)
  {
   b.OpenComponent<EditForm>(0);b.AddAttribute(1,"Model",Lines);b.AddAttribute(2,"ChildContent",(RenderFragment<EditContext>)(_=>child=>{
    child.OpenComponent<SalesLineEditor>(0);child.AddAttribute(1,"Lines",Lines);child.AddAttribute(2,"PriceBasis",Basis);child.AddAttribute(3,"CanOverride",Override);
    child.AddAttribute(4,"LineName",(Func<Guid,string>)(_=>"测试 SKU"));child.AddAttribute(5,"LineHint",(Func<Guid,string>)(_=>"台"));child.CloseComponent();
   }));b.CloseComponent();
  }
 }
 sealed class Harness:Renderer
 {
  readonly ServiceProvider services;readonly int root;public List<QuoteLineInput> Lines=[];
  public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
  public Harness():this(new ServiceCollection().AddLogging().AddSingleton<IJSRuntime,Js>().AddSingleton(new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance)).AddSingleton(new WorkspaceService(null!,null!)).AddSingleton(new SalesService(null!,null!)).BuildServiceProvider()){}
  Harness(ServiceProvider services):base(services,NullLoggerFactory.Instance){this.services=services;root=AssignRootComponentId(new Host());}
  public Task Show(string basis,bool canOverride=true)=>Dispatcher.InvokeAsync(()=>RenderRootComponentAsync(root,ParameterView.FromDictionary(new Dictionary<string,object?>{{"Lines",Lines},{"Basis",basis},{"Override",canOverride}})));
  IEnumerable<IComponent> Children(int id){var frames=GetCurrentRenderTreeFrames(id);foreach(var frame in frames.Array.Take(frames.Count).Where(f=>f.FrameType==RenderTreeFrameType.Component)){yield return frame.Component;foreach(var child in Children(frame.ComponentId))yield return child;}}
  public Task<List<InputNumber<decimal?>>> Prices()=>Dispatcher.InvokeAsync(()=>Children(root).OfType<InputNumber<decimal?>>().Where(c=>c.AdditionalAttributes?.GetValueOrDefault("aria-label") is string label&&label.EndsWith("单价")).ToList());
  public Task Edit(InputNumber<decimal?> input,decimal value)=>Dispatcher.InvokeAsync(()=>input.ValueChanged.InvokeAsync(value));
  protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Task.CompletedTask;
  protected override void HandleException(Exception exception)=>throw new InvalidOperationException("Sales line rendering failed",exception);
  public new async ValueTask DisposeAsync(){await Dispatcher.InvokeAsync(()=>base.Dispose());await services.DisposeAsync();}
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string identifier,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string identifier,CancellationToken cancellationToken,object?[]? args)=>InvokeAsync<T>(identifier,args);
 }
}
#pragma warning restore BL0006
