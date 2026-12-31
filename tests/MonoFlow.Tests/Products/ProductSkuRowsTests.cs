using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Products;
using Xunit;
namespace MonoFlow.Tests;
#pragma warning disable BL0006
public sealed class ProductSkuRowsTests
{
 [Fact]public async Task Product_list_initial_load_and_paging_never_prefetch_skus_and_returning_starts_collapsed()
 {
  await using var h=new Harness();await h.MountList();Assert.Empty(h.Data.Calls);Assert.Equal(new[]{1},h.Data.ListPages);
  await h.ToggleFirstProduct();Assert.Single(h.Data.Calls);
  await h.ToggleFirstProduct();await h.ToggleFirstProduct();Assert.Single(h.Data.Calls);
  await h.Page(2);Assert.Single(h.Data.Calls);Assert.Equal(new[]{1,2},h.Data.ListPages);Assert.Empty(await h.Codes());
  await h.Page(1);Assert.Single(h.Data.Calls);Assert.Empty(await h.Codes());
  await h.ToggleFirstProduct();Assert.Equal(2,h.Data.Calls.Count);Assert.Equal(h.Data.Calls[0].Product,h.Data.Calls[1].Product);
 }
 [Fact]public async Task Collapsed_rows_do_not_query_and_expand_loads_five_at_a_time_with_local_cache()
 {
  await using var h=new Harness();await h.Mount();Assert.Empty(h.Data.Calls);Assert.Empty(await h.Codes());
  await h.Update(true);Assert.Equal(new[]{1},h.Data.Calls.Select(c=>c.Page));Assert.Equal(5,(await h.Codes()).Count);
  await h.Update(false);await h.Update(true);Assert.Single(h.Data.Calls);Assert.Equal(5,(await h.Codes()).Count);
  await h.Click();Assert.Equal(new[]{1,2},h.Data.Calls.Select(c=>c.Page));Assert.Equal(10,(await h.Codes()).Count);
  await h.Click();Assert.Equal(11,(await h.Codes()).Count);Assert.False(await h.HasButton());
  Assert.All(h.Data.Calls,c=>Assert.Equal(5,c.Size));Assert.All(h.Data.Calls,c=>Assert.False(c.Prices));
 }
 [Fact]public async Task Row_failure_is_retryable_without_discarding_previous_pages()
 {
  await using var h=new Harness();await h.Mount();await h.Update(true);h.Data.FailNext=true;
  await h.Click();Assert.Equal(5,(await h.Codes()).Count);Assert.Contains("规格查询失败",await h.Text());
  await h.Click();Assert.Equal(10,(await h.Codes()).Count);Assert.Equal(new[]{1,2,2},h.Data.Calls.Select(c=>c.Page));
 }
 [Fact]public async Task A_new_product_or_price_permission_resets_cached_rows()
 {
  await using var h=new Harness();await h.Mount();await h.Update(true);var original=h.Product;
  h.Product=Guid.NewGuid();await h.Update(false);Assert.Single(h.Data.Calls);await h.Update(true);
  Assert.Equal(new[]{original,h.Product},h.Data.Calls.Select(c=>c.Product));Assert.Equal(5,(await h.Codes()).Count);
  h.Data.Actor=h.Data.Actor with{Grants=[new("product.view",DataScope.All),new("product.price.read",DataScope.All)]};
  await h.Update(true,true);Assert.True(h.Data.Calls.Last().Prices);Assert.Contains("56.50",await h.Text());
  h.Data.Actor=h.Data.Actor with{Grants=[new("product.view",DataScope.All)]};await h.Update(true,false);
  Assert.False(h.Data.Calls.Last().Prices);Assert.DoesNotContain("56.50",await h.Text());
 }
 [Fact]public async Task Expanded_sku_rows_show_disjoint_ranges_for_open_price_tiers()
 {
  await using var h=new Harness();h.Data.Prices=[new(){Minimum=1,UnitPrice=50,TaxRate=13},new(){Minimum=10,UnitPrice=40,TaxRate=13}];
  h.Data.Actor=h.Data.Actor with{Grants=[new("product.view",DataScope.All),new("product.price.read",DataScope.All)]};await h.Mount();await h.Update(true,true);
  var text=await h.Text();Assert.Contains("1 至不足 10 只",text);Assert.Contains("10 只及以上",text);Assert.DoesNotContain("1 只及以上",text);
 }
 [Fact]public async Task Switching_products_while_loading_does_not_apply_the_old_response()
 {
  await using var h=new Harness();await h.Mount();var old=h.Product;var pending=new TaskCompletionSource<PageResult<ProductSpecification>>(TaskCreationOptions.RunContinuationsAsynchronously);
  h.Data.Pending=pending;var loading=h.Update(true);await h.Data.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
  h.Product=Guid.NewGuid();var collapsed=h.Update(false);var switched=h.Update(true);
  try{await h.Dispatcher.InvokeAsync(()=>Assert.Equal(2,h.Data.Calls.Count));}
  finally{pending.TrySetResult(new([new(){Id=Guid.NewGuid(),Code="STALE",Name="旧记录"}],1,1,5));}
  await Task.WhenAll(loading,collapsed,switched).WaitAsync(TimeSpan.FromSeconds(5));
  Assert.DoesNotContain("STALE",await h.Text());Assert.Equal(5,(await h.Codes()).Count);Assert.Equal(new[]{old,h.Product},h.Data.Calls.Select(c=>c.Product));
 }
 public class PageWorkspace:DispatchProxy
 {
  public Actor Actor=new(Guid.NewGuid(),Guid.NewGuid(),"查看人",true,[new("product.view",DataScope.All)]);
  public List<PriceTier> Prices=[new(){Minimum=1,UnitPrice=50,TaxRate=13}];
  public readonly List<(Guid Product,int Page,int Size,bool Prices)> Calls=[];public bool FailNext;
  public readonly List<int> ListPages=[];
  readonly Product[] products=Enumerable.Range(1,40).Select(i=>new Product{Code=$"PRODUCT-{i:00}",Name=$"产品 {i}",Unit="只"}).ToArray();
  public TaskCompletionSource<PageResult<ProductSpecification>>? Pending;public TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
  readonly Dictionary<Guid,List<ProductSpecification>> rows=[];
  protected override object? Invoke(MethodInfo? method,object?[]? args){
   if(method!.Name=="ActorAsync")return Task.FromResult(Actor);
   if(method.Name=="CategoriesAsync")return Task.FromResult<IReadOnlyList<Category>>([]);
   if(method.Name=="ProductPageAsync"){var q=(ProductQuery)args![1]!;ListPages.Add(q.Page);return Task.FromResult(new PageResult<Product>(products.Skip((q.Page-1)*q.PageSize).Take(q.PageSize).ToArray(),products.Length,q.Page,q.PageSize));}
   if(method.Name!="ProductSpecificationsPageAsync")throw new InvalidOperationException("Unexpected eager query: "+method.Name);
   var product=(Guid)args![1]!;var prices=(bool)args[2]!;var query=(ListQuery)args[3]!;Calls.Add((product,query.Page,query.PageSize,prices));
   if(Pending is {} gate){Pending=null;Started.TrySetResult();return gate.Task;}
   if(FailNext){FailNext=false;return Task.FromException<PageResult<ProductSpecification>>(new RuleViolation("规格查询失败"));}
   if(!rows.TryGetValue(product,out var source)){source=Enumerable.Range(0,11).Select(i=>new ProductSpecification{Code=$"SKU-{i:00}",Name=$"规格 {i}",IsDefault=i==0}).ToList();rows[product]=source;}
   var items=source.Skip((query.Page-1)*query.PageSize).Take(query.PageSize).Select(s=>new ProductSpecification{Id=s.Id,Code=s.Code,Name=s.Name,IsDefault=s.IsDefault,Prices=prices?Prices:null}).ToArray();
   return Task.FromResult(new PageResult<ProductSpecification>(items,source.Count,query.Page,query.PageSize));
  }
 }
 sealed class Harness:Renderer
 {
  readonly ServiceProvider services;int root;public Guid Product=Guid.NewGuid();public PageWorkspace Data{get;}public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
  public Harness():this(Create()){}Harness((ServiceProvider Services,PageWorkspace Data) setup):base(setup.Services,NullLoggerFactory.Instance){services=setup.Services;Data=setup.Data;}
  static (ServiceProvider,PageWorkspace) Create(){var workspace=DispatchProxy.Create<IWorkspace,PageWorkspace>();var data=(PageWorkspace)(object)workspace;var js=new Js();var text=new UiText(null!,null!,new(),js,NullLogger<UiText>.Instance);return(new ServiceCollection().AddLogging().AddTestWebAssets().AddSingleton(text).AddSingleton<IJSRuntime>(js).AddSingleton<NavigationManager>(new Navigation()).AddSingleton<WorkspaceListState>().AddSingleton(new WorkspaceService(new Current(data.Actor.Id),new Unit(workspace))).BuildServiceProvider(),data);}
  public Task Mount()=>Dispatcher.InvokeAsync(async()=>{root=AssignRootComponentId(InstantiateComponent(typeof(ProductSkuRows)));await RenderRootComponentAsync(root,Parameters(false,false));});
  public Task MountList()=>Dispatcher.InvokeAsync(async()=>{root=AssignRootComponentId(InstantiateComponent(typeof(MonoFlow.Web.Components.Pages.Products.Products.Products)));await RenderRootComponentAsync(root,ParameterView.Empty);});
  ParameterView Parameters(bool expanded,bool prices)=>ParameterView.FromDictionary(new Dictionary<string,object?>{{"ProductId",Product},{"Unit","只"},{"Expanded",expanded},{"CanReadPrice",prices}});
  public Task Update(bool expanded,bool prices=false)=>Dispatcher.InvokeAsync(()=>RenderRootComponentAsync(root,Parameters(expanded,prices)));
  IEnumerable<RenderTreeFrame> Frames()=>Frames(root);
  IEnumerable<RenderTreeFrame> Frames(int id){var frames=GetCurrentRenderTreeFrames(id);foreach(var frame in frames.Array.Take(frames.Count)){yield return frame;if(frame.FrameType==RenderTreeFrameType.Component)foreach(var child in Frames(frame.ComponentId))yield return child;}}
  public Task<string> Text()=>Dispatcher.InvokeAsync(()=>string.Join("",Frames().Where(f=>f.FrameType is RenderTreeFrameType.Text or RenderTreeFrameType.Markup).Select(f=>f.FrameType==RenderTreeFrameType.Text?f.TextContent:f.MarkupContent)));
  public Task<List<string>> Codes()=>Dispatcher.InvokeAsync(()=>Frames().Where(f=>f.FrameType==RenderTreeFrameType.Text&&f.TextContent.StartsWith("SKU-")).Select(f=>f.TextContent).ToList());
  ulong Button()=>Frames().FirstOrDefault(f=>f.FrameType==RenderTreeFrameType.Attribute&&f.AttributeName=="onclick").AttributeEventHandlerId;
  public Task<bool> HasButton()=>Dispatcher.InvokeAsync(()=>Button()!=0);
  public Task Click()=>Dispatcher.InvokeAsync(()=>{var button=Button();Assert.NotEqual(0UL,button);return DispatchEventAsync(button,null,new MouseEventArgs());});
  public Task ToggleFirstProduct()=>Dispatcher.InvokeAsync(()=>{var frames=Frames().ToArray();for(var i=0;i<frames.Length;i++){if(frames[i].FrameType!=RenderTreeFrameType.Element||frames[i].ElementName!="button")continue;var attributes=frames.Skip(i+1).TakeWhile(f=>f.FrameType==RenderTreeFrameType.Attribute).ToArray();if(attributes.Any(f=>f.AttributeName=="class"&&f.AttributeValue?.ToString()?.Contains("product-sku-toggle")==true))return DispatchEventAsync(attributes.Single(f=>f.AttributeName=="onclick").AttributeEventHandlerId,null,new MouseEventArgs());}throw new InvalidOperationException("No SKU toggle");});
  public Task Page(int page)=>Dispatcher.InvokeAsync(()=>((MonoFlow.Web.Components.Shared.ListPager)Frames().Single(f=>f.FrameType==RenderTreeFrameType.Component&&f.Component is MonoFlow.Web.Components.Shared.ListPager).Component).PageChanged.InvokeAsync(page));
  protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Task.CompletedTask;
  protected override void HandleException(Exception ex)=>throw new InvalidOperationException("SKU rows rendering failed",ex);
  public new async ValueTask DisposeAsync(){await Dispatcher.InvokeAsync(()=>base.Dispose());await services.DisposeAsync();}
 }
 sealed class Current(Guid id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(id);}
 sealed class Navigation:NavigationManager{public Navigation()=>Initialize("http://localhost/","http://localhost/products");protected override void NavigateToCore(string uri,bool forceLoad){}}
 sealed class Unit(IWorkspace workspace):IUnitOfWork{public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>throw new InvalidOperationException("Expected a read-only query");public Task<T> QueryAsync<T>(Func<IWorkspace,Task<T>> action)=>action(workspace);public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>throw new InvalidOperationException("Read only");}
 sealed class Js:IJSRuntime{public ValueTask<T> InvokeAsync<T>(string name,object?[]? args)=>ValueTask.FromResult(default(T)!);public ValueTask<T> InvokeAsync<T>(string name,CancellationToken token,object?[]? args)=>InvokeAsync<T>(name,args);}
}
#pragma warning restore BL0006
