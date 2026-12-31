using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Web;
using MonoFlow.Web.Components.Documents;
using Xunit;

namespace MonoFlow.Tests;

public sealed class DocumentTypeBadgeTests
{
 [Theory]
 [InlineData("/orders/123?section=files","order")]
 [InlineData("contracts/templates#selected","contract")]
 [InlineData("/quotations","quotation")]
 [InlineData("/customers/123?return=orders","")]
 [InlineData(null,"")]
 public void Workspace_paths_keep_the_document_identity(string? path,string kind)
 {
  Assert.Equal(kind,DocumentTypeUi.KindFromPath(path));
 }
 [Theory]
 [InlineData("quotation","doc-kind-quotation","报价")]
 [InlineData("quotations","doc-kind-quotation","报价")]
 [InlineData("order","doc-kind-order","订单")]
 [InlineData("contract","doc-kind-contract","合同")]
 [InlineData("shipment","doc-kind-shipment","发货")]
 [InlineData("loan","doc-kind-loan","租借")]
 public void Document_types_map_to_one_stable_colour_and_label(string kind,string css,string label)
 {
  Assert.Equal(css,DocumentTypeUi.Css(kind));
  Assert.Equal(label,DocumentTypeUi.LabelKey(kind));
  Assert.NotEmpty(DocumentTypeUi.TitleKey(kind));
 }
 [Fact]public void Other_kinds_have_no_document_identity()
 {
  Assert.Equal("",DocumentTypeUi.Css("customer"));
  Assert.Equal("",DocumentTypeUi.LabelKey("customer"));
  Assert.Equal("",DocumentTypeUi.TitleKey("customer"));
 }
 [Fact]public async Task Badge_renders_the_type_label_and_omits_other_kinds()
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var order=await renderer.Dispatcher.InvokeAsync(async()=>{
   var root=await renderer.RenderComponentAsync<DocumentTypeBadge>(ParameterView.FromDictionary(new Dictionary<string,object?>{{nameof(DocumentTypeBadge.Kind),"order"},{nameof(DocumentTypeBadge.Compact),true}}));
   return WebUtility.HtmlDecode(root.ToHtmlString());
  });
  Assert.Contains("doc-type doc-kind-order compact",order);Assert.Contains("订单",order);Assert.Contains("title=\"销售订单\"",order);
  var other=await renderer.Dispatcher.InvokeAsync(async()=>{
   var root=await renderer.RenderComponentAsync<DocumentTypeBadge>(ParameterView.FromDictionary(new Dictionary<string,object?>{{nameof(DocumentTypeBadge.Kind),"customer"}}));
   return root.ToHtmlString();
  });
  Assert.DoesNotContain("doc-type",other);
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string name,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string name,CancellationToken token,object?[]? args)=>InvokeAsync<T>(name,args);
 }
}
