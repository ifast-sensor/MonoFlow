using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;
namespace MonoFlow.Tests;

// No database needed: the carrier is drawn from the same server-read figures the Office fill uses, so the
// layout, the required-field bar and the four self-check gates can all be exercised from a hand-built source.
public sealed class DocumentPdfTests
{
 static readonly DocumentPdfRenderer Renderer=new();
 static DocumentPrintSource Source(string kind,Dictionary<string,string> fields,List<Dictionary<string,string>> items,string banner="报价单 · R3")
  =>new(new PrintTarget(kind,Guid.NewGuid(),kind=="shipment"?null:3),Guid.NewGuid(),7,"QT-2026-0087","issued",new OfficeRenderData(fields,items,banner));
 static string Text(byte[] bytes)
 {
  using var pdf=PdfDocument.Open(new MemoryStream(bytes));
  return string.Concat(pdf.GetPages().Select(page=>ContentOrderTextExtractor.GetText(page)));
 }
 static Dictionary<string,string> Quotation()
  =>new()
  {
   ["company.name"]="宁波某某精密机械有限公司",["customer.name"]="上海某某电子科技有限公司",
   ["document.number"]="QT-2026-0087",["document.date"]="2026-10-17",["document.note"]="",
   ["quotation.contact_name"]="张三",["quotation.contact_phone"]="13800000000",["quotation.contact_email"]="",["quotation.valid_until"]="2026-11-16",
   ["handler.name"]="李四",["handler.phone"]="13800000001",["handler.email"]="sales@example.test",
   ["quotation.tax_basis"]="CNY · 单价未税（行折扣前）；行金额为优惠分摊后含税金额",["quotation.total"]="11300.00",["quotation.terms"]="含税含运，交付后 30 天付款。",
   ["party.account_name"]="宁波某某精密机械有限公司",["party.bank_name"]="中国银行宁波分行",["party.bank_account"]="1234567890",["party.bank_code"]="104332000000"
  };
 static List<Dictionary<string,string>> Items(int count,bool priced=true)
  =>[..Enumerable.Range(1,count).Select(i=>new Dictionary<string,string>
  {
   ["item.index"]=i.ToString(),["item.code"]=($"MX-{i:D3}"),["item.name"]=$"超声波探头\nΦ{10+i} mm 5 MHz",["item.product_name"]="超声波探头",["item.specification"]=$"Φ{10+i} mm 5 MHz",
   ["item.quantity"]=(i*2).ToString(),["item.unit"]="只",
   ["item.unit_price"]=priced?"350.00":"",["item.gross_unit_price"]=priced?"395.50":"",["item.tax_rate"]=priced?"13":"",["item.line_total"]=priced?(i*700).ToString("F2"):""
  })];
 [Fact]public void Missing_gross_unit_price_is_rejected_instead_of_printing_a_blank_or_net_price()
 {
  var items=Items(1);items[0].Remove("item.gross_unit_price");
  Assert.Contains("含税单价",Assert.Throws<RuleViolation>(()=>Renderer.Render("quotation",Source("quotation",Quotation(),items))).Message);
 }
 [Fact]
 public void Quotation_carrier_reads_back_the_server_figures()
 {
  var bytes=Renderer.Render("quotation",Source("quotation",Quotation(),Items(3)));
  Assert.StartsWith("%PDF-",System.Text.Encoding.ASCII.GetString(bytes[..5]),StringComparison.Ordinal);
  Assert.True(bytes.Length<GeneratedFileLimits.MaximumBytes);
  var text=Text(bytes);
  foreach(var want in new[]{"报价单","QT-2026-0087","上海某某电子科技有限公司","11300.00","395.50","超声波探头","Φ11 mm 5 MHz","报价单 · R3","第 1 页"})
   Assert.True(text.Contains(want,StringComparison.Ordinal),"文本层缺少："+want);
  // The draft banner is the anti-impersonation line: it must survive as its own text.
  Assert.Contains("报价单 · R3",text,StringComparison.Ordinal);
 }
 [Fact]
 public void Contract_payments_keep_their_line_breaks()
 {
  var fields=Quotation();
  fields["contract.title"]="超声波检测设备采购合同";fields["contract.total"]="69999.88";
  fields["contract.payments"]="1. 预付款 · 合同生效 · 30% · CNY 20999.96\n2. 到货款 · 验收合格 · 70% · CNY 49000.00";
  fields["contract.tax_basis"]="CNY · 明细单价未税；行金额含税";fields["party.name"]="宁波某某精密机械有限公司";
  fields["party.signer"]="李四";fields["party.signer_title"]="销售总监";fields["contract.counterparty_signer"]="王五";fields["contract.counterparty_signer_title"]="采购经理";
  fields.Remove("quotation.total");fields.Remove("quotation.tax_basis");fields.Remove("quotation.terms");
  var text=Text(Renderer.Render("contract",Source("contract",fields,Items(2))));
  Assert.Contains("超声波检测设备采购合同",text,StringComparison.Ordinal);
  Assert.Contains("预付款",text,StringComparison.Ordinal);
  Assert.Contains("到货款",text,StringComparison.Ordinal);
  Assert.Contains("20999.96",text,StringComparison.Ordinal);
  Assert.Contains("销售总监",text,StringComparison.Ordinal);
 }
 [Fact]
 public void Inclusive_quotation_pdf_labels_and_prints_the_gross_unit_price()
 {
  var fields=Quotation();fields["document.price_basis"]=PricingCalculator.Inclusive;fields["quotation.tax_basis"]="含税报价 · 单价为折扣前价格";
  var items=Items(1);items[0]["item.gross_unit_price"]="395.50";
  var text=Text(Renderer.Render("quotation",Source("quotation",fields,items)));
  var compact=string.Concat(text.Where(c=>!char.IsWhiteSpace(c)));
  Assert.True(compact.Contains("含税单价",StringComparison.Ordinal),text);Assert.Contains("395.50",text);Assert.DoesNotContain("350.00",text);
 }
 [Theory]
 [InlineData("项目订单标题")][InlineData("客户 · 设备 · 借用")][InlineData("客户 · 设备 · 送样")][InlineData("")]
 public void Shipment_carrier_carries_business_title_and_no_price_column(string title)
 {
  var fields=new Dictionary<string,string>
  {
   ["company.name"]="宁波某某精密机械有限公司",["customer.name"]="上海某某电子科技有限公司",
   ["document.number"]="SH-2026-0012",["document.date"]="2026-10-17",["document.note"]="",
   ["shipment.order_number"]="SO-2026-0007",["shipment.address"]="上海市浦东新区某某路 100 号",["shipment.recipient"]="赵六 · 13900000000",
   ["shipment.phone"]="13900000000",["shipment.signature"]="签收人：________  日期：________",["shipment.tracking"]="SF1234567890"
  };
  fields["shipment.title"]=title;
  var text=Text(Renderer.Render("shipment",Source("shipment",fields,Items(4,priced:false),"发货单 · 本批实际发货")));
  if(title.Length>0)Assert.Contains(title,text,StringComparison.Ordinal);
  Assert.Contains("SF1234567890",text,StringComparison.Ordinal);
  Assert.Contains("签收人",text,StringComparison.Ordinal);
  Assert.DoesNotContain("未税单价",text,StringComparison.Ordinal);
  Assert.DoesNotContain("含税金额",text,StringComparison.Ordinal);
 }
 [Fact]
 public void Shipment_long_business_title_wraps_without_losing_text()
 {
  var sample=TemplateTrialData.Samples("shipment")[1];var title="采购项目"+new string('长',116);sample.Fields["shipment.title"]=title;
  var text=Text(Renderer.Render("shipment",Source("shipment",sample.Fields,sample.Items)));
  Assert.Contains(title,string.Concat(text.Where(c=>!char.IsWhiteSpace(c))));
 }
 [Fact]
 public void A_missing_required_field_refuses_instead_of_printing_a_hole()
 {
  var fields=Quotation();fields["quotation.total"]="";
  var error=Assert.Throws<RuleViolation>(()=>Renderer.Render("quotation",Source("quotation",fields,Items(1))));
  Assert.Contains("含税合计",error.Message,StringComparison.Ordinal);
  Assert.Throws<RuleViolation>(()=>Renderer.Render("quotation",Source("quotation",Quotation(),[])));
 }
 [Fact]
 public void Long_codes_and_accounts_wrap_without_losing_text_or_bypassing_self_check()
 {
  var fields=Quotation();
  fields["quotation.terms"]=new string('A',600);
  fields["party.bank_account"]=new string('7',60);
  var items=Items(1);items[0]["item.specification"]="LONG-CODE-"+new string('9',80);
  var bytes=Renderer.Render("quotation",Source("quotation",fields,items));
  // A long paragraph may cross a page; the page footer is drawn between its halves, so compare after removing it.
  var text=System.Text.RegularExpressions.Regex.Replace(string.Concat(Text(bytes).Where(c=>!char.IsWhiteSpace(c))),@"第\d+页","");
  Assert.Contains(fields["quotation.terms"],text);Assert.Contains(fields["party.bank_account"],text);Assert.Contains(items[0]["item.specification"],text);
  Assert.Contains("宽于可写区域",Assert.Throws<RuleViolation>(()=>PdfSelfCheck.Verify(bytes,[],1)).Message);
 }
 [Fact]
 public void A_long_document_paginates_and_numbers_every_page()
 {
  var text=Text(Renderer.Render("quotation",Source("quotation",Quotation(),Items(120))));
  Assert.Contains("第 1 页",text,StringComparison.Ordinal);
  Assert.Contains("第 3 页",text,StringComparison.Ordinal);
  // A page break repeats the header instead of orphaning rows: 120 detail rows cannot fit on one page.
  Assert.True(text.Split("明细 · 产品名称").Length-1>=3,$"表头只重复了 {text.Split("明细 · 产品名称").Length-1} 次。");
 }
}
