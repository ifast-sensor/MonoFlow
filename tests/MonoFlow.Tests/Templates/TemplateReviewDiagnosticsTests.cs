using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed class TemplateReviewDiagnosticsTests
{
 [Theory][InlineData("{customer.name}")][InlineData("{{ customer.name }}")][InlineData("${customer.name}")]
 public void Literal_field_references_are_reported_without_changing_literal_semantics(string literal)
 {
  var s=new TemplateStructure{Nodes=[new("p","正文","原文","")]};var m=TemplateMapping.Empty(s);var b=m.Bindings[0];b.Field="$text";b.Text="客户："+literal;
  m.Validate("quotation",s,false);
  var issue=Assert.Single(TemplateReviewDiagnostics.Inspect("quotation",s,m));Assert.Equal("literal_field_reference",issue.Code);Assert.Equal("customer.name",Assert.Single(issue.Arguments));Assert.Equal(b.Text,b.Resolve("原文",new Dictionary<string,string>{{"customer.name","客户值"}}));
  b.Field="customer.name";b.Text="";b.Prefix="客户：";b.Suffix="\n固定说明";
  Assert.Empty(TemplateReviewDiagnostics.Inspect("quotation",s,m));Assert.Equal("客户：客户值\n固定说明",b.Resolve("原文",new Dictionary<string,string>{{"customer.name","客户值"}}));
  b.Field="$text";b.Text="数学集合 {a,b} 和 {unknown.name}";Assert.Empty(TemplateReviewDiagnostics.Inspect("quotation",s,m));
 }
 [Theory][InlineData("docx")][InlineData("xlsx")]
 public void Group_without_loop_reports_cleared_rows_and_disappears_when_a_loop_is_added(string format)
 {
  var (_,s,m)=TemplateGroupingTests.Fixture(format);var heading=s.Nodes.Single(n=>n.Text=="第二分组标题");var second=m.Loops.Keys.Last();
  m.RowRoles[heading.Group]=TemplateRoles.Group;m.RowRoles[second]=TemplateRoles.Sample;m.RepeatGroups.Remove(second);
  foreach(var n in s.Nodes.Where(n=>n.Group==second))m.Bindings.Single(b=>b.Key==n.Key).Field="$clear";
  var issue=Assert.Single(TemplateReviewDiagnostics.Inspect("quotation",s,m));Assert.Equal("group_without_repeat",issue.Code);Assert.Equal(new[]{"1","1"},issue.Arguments);Assert.Contains(heading.Key,issue.Keys);
  var read=JsonSerializer.SerializeToElement(TemplateReadContext.Create("quotation",s,m));var after=JsonSerializer.SerializeToElement(TemplateReadContext.ReviewState("quotation",s,m));
  Assert.Equal(read.GetProperty("diagnostics").GetRawText(),after.GetProperty("diagnostics").GetRawText());
  // Warnings do not invent a loop, clear data or prevent an intentional fixed section.
  Assert.Single(m.Loops);m.Validate("quotation",s,false);
  m.RepeatGroups[second]="服务";Assert.Empty(TemplateReviewDiagnostics.Inspect("quotation",s,m));
 }
 [Fact]
 public void Unclassified_rows_do_not_invent_business_groups()
 {
  var (_,s,m)=TemplateGroupingTests.Fixture("xlsx");m.RepeatGroups.Clear();foreach(var b in m.Bindings)b.Field="$clear";
  Assert.Empty(TemplateReviewDiagnostics.Inspect("quotation",s,m));
 }
}
