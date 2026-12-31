using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

// No database needed: the artifact lane depends on model text never becoming markup, on a stable render,
// and on server-read figures being the ones that reach the file.
public sealed class ArtifactTests
{
 static string Html(ArtifactSnapshot snapshot,string layout="report")=>System.Text.Encoding.UTF8.GetString(new HtmlArtifactRenderer().Render("html",layout,snapshot));
 [Fact]
 public void Model_text_cannot_become_markup_and_the_banner_is_always_present()
 {
  var html=Html(new ArtifactSnapshot(new ArtifactContent("整理",[new ArtifactBlock("paragraph","<script>alert(1)</script> 报价 <b>粗</b>")]),[]));
  Assert.DoesNotContain("<script>",html,StringComparison.Ordinal);
  Assert.DoesNotContain("<b>粗</b>",html,StringComparison.Ordinal);
  Assert.Contains("&lt;script&gt;alert(1)",html,StringComparison.Ordinal);
  Assert.Contains("default-src 'none'",html,StringComparison.Ordinal);
  Assert.Contains("不是业务单据",html,StringComparison.Ordinal);
 }
 [Fact]
 public void Same_draft_renders_identically()
 {
  var renderer=new HtmlArtifactRenderer();
  var snapshot=new ArtifactSnapshot(new ArtifactContent("整理",[new ArtifactBlock("table","",new ArtifactTable(["客户","金额"],[["甲","100"]]))]),[]);
  Assert.Equal(renderer.Render("html","report",snapshot),renderer.Render("html","report",snapshot));
 }
 [Fact]
 public void Document_block_renders_server_values_and_refuses_a_missing_read()
 {
  var data=new ArtifactData("quotation",Guid.NewGuid(),null,["document.number","quotation.total"]);
  var document=new ResolvedDocument(data,"QT-2026-0087","报价单 QT-2026-0087 · V3",[new ArtifactField("单据编号","QT-2026-0087"),new ArtifactField("优惠后含税总额","11300.00")],[]);
  var content=new ArtifactContent("整理",[new ArtifactBlock("document","说明文字，数字不采信",null,data)]);
  var html=Html(new ArtifactSnapshot(content,[document]));
  Assert.Contains("QT-2026-0087",html,StringComparison.Ordinal);
  Assert.Contains("11300.00",html,StringComparison.Ordinal);
  Assert.Contains("说明文字",html,StringComparison.Ordinal);
  Assert.Contains("单据数据未读取到",Assert.Throws<RuleViolation>(()=>Html(new ArtifactSnapshot(content,[]))).Message,StringComparison.Ordinal);
 }
 [Fact]
 public void Defective_shape_is_rejected_before_storage()
 {
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("标题",[new ArtifactBlock("table","",new ArtifactTable(["客户","金额"],[["甲"]]))]).Validate());
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("标题",[]).Validate());
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("",[new ArtifactBlock("paragraph","正文")]).Validate());
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("标题",[new ArtifactBlock("note","未知类型")]).Validate());
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("标题",[new ArtifactBlock("document","缺少来源")]).Validate());
 }
 [Fact]
 public void Control_characters_stop_at_the_door()
 {
  // PostgreSQL refuses NUL inside text and a PDF text layer silently drops other control bytes.
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("标题",[new ArtifactBlock("paragraph","正文\u0001")]).Validate());
 }
 [Fact]
 public void Only_the_formats_this_build_can_render_are_offered()
 {
  var renderer=new HtmlArtifactRenderer();
  Assert.Equal(["html"],renderer.Formats);
  Assert.Throws<RuleViolation>(()=>renderer.Render("pdf","report",new ArtifactSnapshot(new ArtifactContent("整理",[new ArtifactBlock("paragraph","正文")]),[])));
  Assert.Throws<RuleViolation>(()=>renderer.Render("html","ledger",new ArtifactSnapshot(new ArtifactContent("整理",[new ArtifactBlock("paragraph","正文")]),[])));
 }
 [Fact]
 public void The_pdf_lane_ships_its_own_fonts()
 {
  // The deployment target has no CJK font guarantee, so the faces are part of the build output.
  Assert.True(PdfFontSet.AssetsPresent(),"Artifacts/Fonts 下的随包字体未进入构建输出。");
 }
 [Fact]
 public void Pdf_writes_the_server_figures_into_the_text_layer()
 {
  var data=new ArtifactData("quotation",Guid.NewGuid(),null,["document.number","quotation.total"]);
  var document=new ResolvedDocument(data,"QT-2026-0087","报价单 QT-2026-0087 · V3",[new ArtifactField("单据编号","QT-2026-0087"),new ArtifactField("优惠后含税总额","11300.00")],
   [new ArtifactTable(["品名","数量"],[["主机","2"]])]);
  var content=new ArtifactContent("交付核对",[new ArtifactBlock("document","以下数字由系统读取",null,data),new ArtifactBlock("paragraph","金额以系统为准，本段只写结论。")]);
  var bytes=new PdfArtifactRenderer().Render("pdf","report",new ArtifactSnapshot(content,[document]));
  Assert.StartsWith("%PDF-",System.Text.Encoding.ASCII.GetString(bytes[..5]),StringComparison.Ordinal);
  // No subsetting: the cost is two whole faces, so the storage ceiling must hold for the smallest file.
  Assert.True(bytes.Length<GeneratedFileLimits.MaximumBytes,$"最小 PDF 已达 {bytes.Length:N0} B。");
  using var pdf=UglyToad.PdfPig.PdfDocument.Open(new MemoryStream(bytes));
  var text=UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(pdf.GetPage(1));
  Assert.Contains("11300.00",text,StringComparison.Ordinal);
  Assert.Contains("优惠后含税总额",text,StringComparison.Ordinal);
  Assert.Contains("不是业务单据",text,StringComparison.Ordinal);
  Assert.False(text.Contains('\0'),"提取文本含缺字位。");
  // A field band must pair one caption with one value: a value echoed across caption columns misreports the
  // document, and the strings-only assertion above cannot see that.
  Assert.Equal(1,text.Split("11300.00").Length-1);
  Assert.Equal(1,text.Split("优惠后含税总额").Length-1);
  Assert.Equal(1,text.Split("单据编号").Length-1);
 }
 [Fact]
 public void Pdf_refuses_a_glyph_the_shipped_face_does_not_have()
 {
  // A missing glyph would silently vanish from the file; refusing is the only honest outcome.
  // U+FDD0 is a Unicode noncharacter, so no font can ever map it.
  var error=Assert.Throws<RuleViolation>(()=>new PdfArtifactRenderer().Render("pdf","report",
   new ArtifactSnapshot(new ArtifactContent("整理",[new ArtifactBlock("paragraph","规格 \uFDD0 异常")]),[])));
  Assert.Contains("随包字体不支持的字符",error.Message,StringComparison.Ordinal);
 }
 [Fact]
 public void Only_a_registered_renderer_can_be_asked_for()
 {
  using var composite=new ArtifactRenderers([new HtmlArtifactRenderer(),new PdfArtifactRenderer(),new WordArtifactRenderer(),new ExcelArtifactRenderer()]);
  // Neither list may drift: a declared format without a renderer would be offered and refused, a rendered
  // format that is not declared would never be offered.
  Assert.Equal(ArtifactFormats.Declared.OrderBy(f=>f,StringComparer.Ordinal),composite.Formats);
  var snapshot=new ArtifactSnapshot(new ArtifactContent("整理",[new ArtifactBlock("paragraph","正文")]),[]);
  Assert.StartsWith("<!DOCTYPE html>",System.Text.Encoding.UTF8.GetString(composite.Render("html","report",snapshot)),StringComparison.Ordinal);
  Assert.Throws<RuleViolation>(()=>composite.Render("pptx","report",snapshot));
 }
 [Fact]
 public void Office_artifacts_are_built_from_the_same_ir_and_carry_the_same_notice()
 {
  var data=new ArtifactData("contract",Guid.NewGuid(),null,["document.number"]);
  var document=new ResolvedDocument(data,"CT-2026-0007","合同 CT-2026-0007",[new ArtifactField("单据编号","CT-2026-0007")],
   [new ArtifactTable(["品名","数量","单价"],[["主机","2","12.50"],["辅料 007","10","1.00"]])]);
  var content=new ArtifactContent("交付核对",[new ArtifactBlock("document","以下数字由系统读取",null,data),
   new ArtifactBlock("paragraph","<script>alert(1)</script> 只当作文字"),
   new ArtifactBlock("table","",new ArtifactTable(["项次","结论"],[["1","通过"]]))]);
  var snapshot=new ArtifactSnapshot(content,[document]);
  foreach(var format in new[]{"docx","xlsx"})
  {
   var bytes=format=="docx"?new WordArtifactRenderer().Render(format,"report",snapshot):new ExcelArtifactRenderer().Render(format,"report",snapshot);
   // A package the strict upload reader accepts is the same package Word and Excel open.
   new OfficeTemplateInspector().Inspect("产物."+format,bytes);
   using var package=new System.IO.Compression.ZipArchive(new MemoryStream(bytes),System.IO.Compression.ZipArchiveMode.Read);
   var xml=string.Concat(package.Entries.Where(entry=>entry.FullName.EndsWith(".xml")||entry.FullName.EndsWith(".rels")).Select(Read));
   Assert.Contains(ArtifactNotice.Banner,xml,StringComparison.Ordinal);
   Assert.Contains("CT-2026-0007",xml,StringComparison.Ordinal);
   Assert.Contains("alert(1)",xml,StringComparison.Ordinal);
   Assert.DoesNotContain("<script>",xml,StringComparison.Ordinal);
  }
 }
 [Fact]
 public void Xlsx_keeps_a_leading_zero_code_as_text_but_counts_a_figure()
 {
  var bytes=new ExcelArtifactRenderer().Render("xlsx","report",new ArtifactSnapshot(new ArtifactContent("核对",
   [new ArtifactBlock("table","",new ArtifactTable(["编码","单价","数量"],[["007","12.50","3"],["008","1.5","10"]]))]),[]));
  using var package=new System.IO.Compression.ZipArchive(new MemoryStream(bytes),System.IO.Compression.ZipArchiveMode.Read);
  var sheet=Read(package.GetEntry("xl/worksheets/sheet1.xml")!);
  // Summable, and the money column keeps two decimals through the built-in format instead of the text it came in as.
  Assert.Contains("<v>12.50</v>",sheet,StringComparison.Ordinal);
  Assert.Contains("<v>3</v>",sheet,StringComparison.Ordinal);
  Assert.Contains("s=\"7\"",sheet,StringComparison.Ordinal);
  Assert.DoesNotContain("<v>007</v>",sheet,StringComparison.Ordinal);
  Assert.Contains(">007<",sheet,StringComparison.Ordinal);
  Assert.Contains("<v>1.5</v>",sheet,StringComparison.Ordinal);
 }
 static string Read(System.IO.Compression.ZipArchiveEntry entry)
 {
  using var stream=entry.Open();using var reader=new System.IO.StreamReader(stream,System.Text.Encoding.UTF8);
  return reader.ReadToEnd();
 }
}
