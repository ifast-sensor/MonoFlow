using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class QuotationPrintTests
{
 [PostgreSqlFact]
 public Task Inclusive_quote_preserves_original_prices_title_and_print_values()=>DbUpMigrationTests.InDatabase(async cs=>{
  await using var f=await RemainingRolloutTests.Fixture.Create(cs);
  var draft=new QuoteDraft{CustomerId=f.Customer.Id,PriceBasis=PricingCalculator.Inclusive,DiscountReason="按约定含税价格",Lines=[new(){ProductId=f.Product.Id,Quantity=1,GrossUnitPrice=200,TaxRate=13},new(){ProductId=f.Product.Id,Quantity=200,GrossUnitPrice=20,TaxRate=13}]};
  await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());var quote=await f.Sales.QuoteAsync(draft.Id);
  Assert.Equal(4200m,quote.Gross);Assert.Equal(quote.Gross,quote.Net+quote.Tax);Assert.StartsWith(f.Customer.Name,quote.Title);
  var source=await f.Db.RunAsync(async db=>await DocumentPrintService.Source(db,await db.ActorAsync(await f.User.GetIdAsync()),new("quotation",quote.Id)));
  Assert.Empty(source.Data.Banner);Assert.Equal("200.00",source.Data.Items[0]["item.gross_unit_price"]);Assert.Equal("20.00",source.Data.Items[1]["item.gross_unit_price"]);Assert.Equal("4200.00",source.Data.Fields["quotation.total"]);Assert.Equal("含税合计",source.Data.Fields["quotation.total_label"]);Assert.EndsWith("报价单",source.Data.Fields["quotation.title"]);
  foreach(var format in new[]{"docx","xlsx"}){
   var bytes=TemplateIntakeTests.Zip(TemplateIntakeTests.Entries("quotation",format));var inspector=new OfficeTemplateInspector();var structure=inspector.Inspect("q."+format,bytes);var mapping=TemplateIntakeTests.GoodMapping("quotation",structure);
   QuotationPrint.ApplyInclusiveFormat(structure,mapping);mapping.Validate("quotation",structure,true);
   var output=new OfficeTemplateRenderer().Render(format,"quotation",bytes,mapping,source.Data);
   var result=inspector.Inspect("out."+format,output);
   if(format=="xlsx"){
    using var zip=new System.IO.Compression.ZipArchive(new MemoryStream(output));
    using var sheet=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
    var cells=System.Xml.Linq.XDocument.Load(sheet).Descendants().Where(e=>e.Name.LocalName=="c").ToArray();
    foreach(var price in new[]{"200.00","20.00"})Assert.Contains(cells,c=>c.Elements().Any(e=>e.Name.LocalName=="v"&&e.Value==price)&&((string?)c.Attribute("t") is null or "n"));
   }
   Assert.Contains(result.Nodes,n=>n.Text=="200.00");Assert.Contains(result.Nodes,n=>n.Text=="20.00");Assert.DoesNotContain(result.Nodes,n=>n.Text=="176.99115"||n.Text=="17.699115"||n.Text.Contains("报价草稿"));
  }
  draft.Version=quote.Version;draft.NegotiatedGross=4000;await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());quote=await f.Sales.QuoteAsync(draft.Id);
  Assert.Equal("优惠后含税合计",QuotationPrint.TotalLabel(quote.Lines));Assert.Equal(4000m,quote.Gross);Assert.Equal(200m,quote.Lines[0].GrossUnitPrice);Assert.Equal(20m,quote.Lines[1].GrossUnitPrice);
 });
 [Theory][InlineData("quotation")][InlineData("shipment")][InlineData("contract")]
 public void Production_has_no_injected_banner_but_trial_watermark_remains(string kind)
 {
  foreach(var format in new[]{"docx","xlsx"}){
   var bytes=TemplateIntakeTests.Zip(TemplateIntakeTests.Entries(kind,format));var inspector=new OfficeTemplateInspector();var mapping=TemplateIntakeTests.GoodMapping(kind,inspector.Inspect("t."+format,bytes));var sample=TemplateTrialData.Samples(kind)[0];var renderer=new OfficeTemplateRenderer();
   var production=inspector.Inspect("p."+format,renderer.Render(format,kind,bytes,mapping,new(sample.Fields,sample.Items,"")));
   Assert.DoesNotContain(production.Nodes,n=>n.Text.Contains(TemplateTrialData.Watermark));
   var trial=renderer.Render(format,kind,bytes,mapping,sample);using var zip=new System.IO.Compression.ZipArchive(new MemoryStream(trial));
   Assert.Contains(zip.Entries.Where(e=>e.FullName.EndsWith(".xml")).Select(e=>{using var reader=new StreamReader(e.Open());return reader.ReadToEnd();}),s=>s.Contains(TemplateTrialData.Watermark));
  }
 }
 [Fact]
 public void Inclusive_mapping_edits_are_reviewable_and_do_not_invent_discounts()
 {
  var structure=new TemplateStructure{Nodes=[new("title","title","超声波螺栓预紧力测量系统报价","heading"),new("price","price","单价","heading"),new("totalLabel","totalLabel","优惠后总价：含税13%总价（大写）人民币：","footer"),new("total","total","4200","footer"),new("item","item","176.99","items")]};
  var mapping=TemplateMapping.Empty(structure);mapping.RepeatGroup="items";foreach(var b in mapping.Bindings)b.Field="$keep";
  mapping.Bindings.Single(b=>b.Key=="item").Field="item.unit_price";mapping.Bindings.Single(b=>b.Key=="total").Field="quotation.total";
  QuotationPrint.ApplyInclusiveFormat(structure,mapping);
  Assert.Equal("quotation.title",mapping.Bindings[0].Field);Assert.Equal("含税单价",mapping.Bindings[1].Text);Assert.Equal("quotation.total_label",mapping.Bindings[2].Field);Assert.Equal("item.gross_unit_price",mapping.Bindings[4].Field);
  var once=JsonSerializer.Serialize(mapping);QuotationPrint.ApplyInclusiveFormat(structure,mapping);Assert.Equal(once,JsonSerializer.Serialize(mapping));Assert.Contains("大写",structure.Nodes[2].Text);
  Assert.Equal("含税合计",QuotationPrint.TotalLabel([new(){DiscountPercent=0,AllocatedDiscount=0}]));Assert.Equal("优惠后含税合计",QuotationPrint.TotalLabel([new(){DiscountPercent=5}]));
  Assert.Contains("各行税率",QuotationPrint.TaxBasis([new(){TaxRate=13},new(){TaxRate=6}]));Assert.Equal("业务报价单",QuotationPrint.Title("业务报价单"));
 }
}
