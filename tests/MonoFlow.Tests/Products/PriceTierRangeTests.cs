using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Products;
using Xunit;
namespace MonoFlow.Tests;
public sealed class PriceTierRangeTests
{
 [Fact]public async Task Open_tiers_display_the_next_minimum_as_exclusive_including_fractional_quantities()
 {
  var tiers=new List<PriceTier>{new(){Minimum=1,UnitPrice=10},new(){Minimum=10,UnitPrice=9}};
  TierPricing.Validate(tiers);Assert.Same(tiers[0],TierPricing.Find(tiers,9.99m));Assert.Same(tiers[1],TierPricing.Find(tiers,10));
  Assert.Equal("1 至不足 10 只",await Render(tiers[0],10));Assert.Equal("10 只及以上",await Render(tiers[1],null));
  Assert.Equal("0.5 至不足 1.5 只",await Render(new(){Minimum=.5m},1.5m));
 }
 [Fact]public async Task Explicit_maximum_keeps_inclusive_bound_and_does_not_hide_gaps()
 {
  Assert.Equal("1–5 只",await Render(new(){Minimum=1,Maximum=5},10));
 }
 static async Task<string> Render(PriceTier tier,decimal? next)
 {
  var js=new Js();using var text=new UiText(null!,null!,new LanguageNotifications(),js,NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(js).BuildServiceProvider();await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  return WebUtility.HtmlDecode(await renderer.Dispatcher.InvokeAsync(async()=>(await renderer.RenderComponentAsync<PriceTierRange>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Tier",tier},{"NextMinimum",next},{"Unit","只"}}))).ToHtmlString())).Trim();
 }
 sealed class Js:IJSRuntime{public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);}
}
