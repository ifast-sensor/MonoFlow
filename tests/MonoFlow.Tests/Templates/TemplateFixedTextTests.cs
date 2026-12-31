using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class TemplateFixedTextTests
{
 [Theory][InlineData("docx")][InlineData("xlsx")]
 public void Fixed_text_patch_preview_and_output_agree_without_changing_the_source(string format)
 {
  var bytes=TemplateIntakeTests.Sample("shipment",format);var inspector=new OfficeTemplateInspector();var source=inspector.Inspect("source."+format,bytes);
  var node=source.Nodes.Single(n=>n.Text.Contains("SAMPLE_PRIVATE"));var mapping=TemplateIntakeTests.GoodMapping("shipment",source);
  const string text="固定抬头 & <文字>\n第二行 {{item.brand_manufacturer}}";
  var patch=new TemplatePatch(null,null,[new(node.Key,"$text","","",text)],[],"Replace literal");
  patch=JsonSerializer.Deserialize<TemplatePatch>(JsonSerializer.Serialize(patch))!;
  var applied=TemplatePatchRules.Apply(patch,source,"shipment",mapping);applied.Validate("shipment",source,true);
  Assert.Equal("$clear",mapping.Bindings.Single(b=>b.Key==node.Key).Field);
  var binding=applied.Bindings.Single(b=>b.Key==node.Key);var sample=TemplateTrialData.Samples("shipment")[0];
  Assert.Equal(text,sample.PreviewValue(node.Text,binding,"pending"));
  var output=new OfficeTemplateRenderer().Render(format,"shipment",bytes,applied,sample);var rendered=inspector.Inspect("output."+format,output);
  Assert.Contains(rendered.Nodes,n=>n.Text.Contains("固定抬头 & <文字>")&&n.Text.Contains("第二行 {{item.brand_manufacturer}}"));
  Assert.DoesNotContain("SAMPLE_PRIVATE",DocumentPrintTests.Text(output));Assert.Contains("SAMPLE_PRIVATE",DocumentPrintTests.Text(bytes));
  var restored=TemplatePatchRules.Apply(new(null,null,[new(node.Key,"$keep","","")],[],"Restore original"),source,"shipment",applied);
  var original=restored.Bindings.Single(b=>b.Key==node.Key);Assert.Empty(original.Text);Assert.Equal(node.Text,original.Resolve(node.Text,sample.Fields));
 }
 [Fact]public void Fixed_text_is_explicit_and_bounded()
 {
  var source=new TemplateStructure{Nodes=[new("p1","正文","旧客户","")]};var mapping=TemplateMapping.Empty(source);
  foreach(var text in new[]{"", " ",new string('字',4001)})Assert.NotNull(TemplatePatchRules.Invalid(new(null,null,[new("p1","$text","","",text)],[],"Literal"),source,"shipment","",mapping));
  Assert.Equal("pending",TemplateTrialData.Samples("shipment")[0].PreviewValue("旧客户",mapping.Bindings[0],"pending"));
  Assert.Single(TemplateFields.For("shipment"),f=>f.Code.Contains("brand")||f.Code.Contains("manufacturer"));
 }
}
