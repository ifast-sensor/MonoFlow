using System.Text.Json;
using MonoFlow.Domain;
using MonoFlow.Web.Components.Products;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
 [Theory]
 [InlineData("超声波拾取器","长探针 54mm · 定制")]
 [InlineData("传感器粘接胶","50ml 装")]
 [InlineData("信号线缆 · RG174","FFA 公头–Q9A 公头 · RG174 · 定制长度")]
 public async Task Line_identity_uses_the_same_snapshot_rule_and_keeps_product_context(string product,string sku)
 {
  var spec=new LineSpecification{Kind="standard",SpecificationId=Guid.NewGuid(),Code="SNAPSHOT-SKU",Name=sku,Values=[new(){Name="长度",Number=15,Unit="m"}]};
  var json=JsonSerializer.Serialize(spec);
  var html=await Render<SpecificationSummary>(new(){["ProductName"]=product,["ProductCode"]="MODEL",["Json"]=json,["Description"]="完整的原始说明",["GroupName"]="主机配件"});
  Assert.Contains($">{product} · {sku}</strong>",html);Assert.DoesNotContain($">{sku}</strong>",html);Assert.Contains("SNAPSHOT-SKU",html);
  Assert.DoesNotContain("所属产品",html);
  Assert.Contains("长度：15 m",html);Assert.Contains("主机配件",html);
  Assert.DoesNotContain("标准规格",html);Assert.DoesNotContain("本单定制",html);
  Assert.Matches("(?s)<details[^>]*>.*完整的原始说明.*</details>",html);Assert.DoesNotMatch("<details[^>]*\\sopen",html);
  Assert.Equal(json,JsonSerializer.Serialize(spec));
 }

 [Theory]
 [InlineData("传感器粘接胶","50ml 装","传感器粘接胶 · 50ml 装")]
 [InlineData("校准服务","校准服务","校准服务")]
 [InlineData("  信号线缆  ","  6m  ","信号线缆 · 6m")]
 [InlineData("旧产品","","旧产品")]
 [InlineData("","独立规格名称","独立规格名称")]
 public async Task Line_title_combines_product_and_specification_without_empty_or_duplicate_segments(string product,string sku,string expected)
 {
  var json=JsonSerializer.Serialize(new LineSpecification{Kind="standard",Name=sku});
  var html=await Render<SpecificationSummary>(new(){["ProductName"]=product,["Json"]=json});
  Assert.Contains($">{expected}</strong>",html);Assert.DoesNotContain("所属产品",html);
 }

 [Fact]public async Task Customized_lines_show_effective_values_instead_of_the_outdated_base_name()
 {
  var basis=LineSpecification.FromSku(new(){Id=Guid.NewGuid(),Code="CABLE-6M",Name="6m Q9 母头",Values=[new(){Name="长度",Number=6,Unit="m"},new(){Name="接头",Text="Q9 母头"}]});
  var custom=basis.WithCustomization([new(){Name="长度",Number=10,Unit="m"},new(){Name="接头",Text="SMA 公头"}]);
  var html=await Render<SpecificationSummary>(new(){["ProductName"]="信号线缆",["Json"]=JsonSerializer.Serialize(custom)});
  Assert.Contains(">信号线缆</strong>",html);Assert.Contains("本单定制",html);Assert.Contains("基础 SKU：CABLE-6M",html);
  Assert.Contains("长度：10 m",html);Assert.Contains("接头：SMA 公头",html);Assert.DoesNotContain("Q9 母头",html);Assert.DoesNotContain("6m Q9",html);
  Assert.DoesNotContain("<details",html);Assert.Equal(6,basis.Values[0].Number);
 }

 [Theory][InlineData(null)][InlineData("{}")] public async Task Legacy_lines_without_a_sku_keep_the_product_and_have_no_empty_details(string? json)
 {
  var html=await Render<SpecificationSummary>(new(){["ProductName"]="旧产品",["ProductCode"]="OLD-MODEL",["Json"]=json});
  Assert.Contains(">旧产品</strong>",html);Assert.Contains("OLD-MODEL",html);Assert.DoesNotContain("<details",html);Assert.DoesNotContain("所属产品",html);
 }

 [Fact]public async Task Sales_lines_keep_prices_private_and_discounts_visible_only_when_present()
 {
  var document=new SalesDocument{Lines=[new(){ProductName="配件",Unit="只",Quantity=15,UnitPrice=44.25m,GrossUnitPrice=50,TaxRate=13,DiscountPercent=0,Gross=750,PriceSource="sku",PriceRevision=7,Description="勿丢失说明"}]};
  var html=await Render<SalesLines>(new(){["Document"]=document,["Amounts"]=true});
  Assert.DoesNotContain("折扣 / 税率",html);Assert.DoesNotContain("减免 %",html);Assert.DoesNotContain(">单位</th>",html);Assert.Contains("15 只",html);Assert.Contains("13%",html);
  Assert.Matches("(?s)<details[^>]*>.*未税单价.*44.25.*价格版本 7.*</details>",html);
  Assert.Equal(750,document.Lines[0].Gross);Assert.Equal(50,document.Lines[0].GrossUnitPrice);
  document.Lines[0].DiscountPercent=5;
  Assert.Contains("减免 %",await Render<SalesLines>(new(){["Document"]=document,["Amounts"]=true}));
  html=await Render<SalesLines>(new(){["Document"]=document,["Amounts"]=false});
  foreach(var secret in new[]{"含税单价","未税单价","44.25","750.00","价格版本","减免 %","13%"})Assert.DoesNotContain(secret,html);
  Assert.Contains("勿丢失说明",html);
 }

 [Fact]public async Task Historical_lines_show_unrecorded_prices_without_aggregate_totals()
 {
  var document=new SalesDocument{Lines=[new(){ProductName="主机",Unit="台",Quantity=2,PriceSource=PricingCalculator.UnrecordedPriceSource},new(){ProductName="配件",Unit="只",Quantity=1,UnitPrice=10,TaxRate=13,DiscountPercent=0,Gross=11.3m,PriceSource="manual"}]};
  var html=await Render<SalesLines>(new(){["Document"]=document,["Amounts"]=true});
  Assert.Contains("未记录",html);Assert.DoesNotContain("手动定价",html.Split("配件")[0]);Assert.Contains("11.30",html);Assert.DoesNotContain("含税合计",html);
  html=await Render<SalesLines>(new(){["Document"]=document,["Amounts"]=true,["ShowTotals"]=false});
  Assert.DoesNotContain("含税合计",html);
 }

 [Fact]public async Task Shared_line_display_encodes_user_content_and_does_not_treat_description_as_markup()
 {
  var spec=new LineSpecification{Kind="standard",Name="<script>sku</script>",Code="<b>code</b>"};
  var html=await Render<SpecificationSummary>(new(){["ProductName"]="<img src=x>",["Description"]="<script>description</script>",["Json"]=JsonSerializer.Serialize(spec)},decode:false);
  Assert.DoesNotContain("<script>",html);Assert.DoesNotContain("<img src=x>",html);Assert.Contains("&lt;script&gt;",html);
 }
}
