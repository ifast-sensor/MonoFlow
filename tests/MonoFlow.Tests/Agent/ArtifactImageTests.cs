using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;
namespace MonoFlow.Tests;

// 图示走的是“模型写形状、系统出像素”的路线：白名单决定什么能进文件，随包字体决定文字是否真的落纸。
public sealed class ArtifactImageTests
{
 const string Chart="""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 400 200"><rect x="0" y="0" width="400" height="200" fill="#ffffff"/><rect x="20" y="20" width="120" height="60" fill="#ff0000"/><text x="200" y="120" font-size="24" text-anchor="middle">月度趋势</text></svg>""";
 static readonly XNamespace A="http://schemas.openxmlformats.org/drawingml/2006/main",
  R="http://schemas.openxmlformats.org/officeDocument/2006/relationships",
  S="http://schemas.openxmlformats.org/spreadsheetml/2006/main",
  D="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
 static ArtifactSnapshot Snapshot(string svg=Chart)=>new(new ArtifactContent("图示整理",[new ArtifactBlock("image","月度趋势",Svg:svg)]),[]);
 [Fact]
 public void Whitelist_rebuild_drops_scripts_links_and_external_references()
 {
  var sanitized=ArtifactSvg.Sanitize("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10" onload="alert(1)"><script>alert(1)</script><a href="javascript:alert(1)"><rect width="1" height="1"/></a><rect width="10" height="10" fill="url(http://evil/x.svg)"/><image href="https://evil/x.png"/><text onclick="alert(1)">合格</text></svg>""");
  Assert.DoesNotContain("script",sanitized,StringComparison.OrdinalIgnoreCase);
  Assert.DoesNotContain("onload",sanitized,StringComparison.OrdinalIgnoreCase);
  Assert.DoesNotContain("javascript",sanitized,StringComparison.OrdinalIgnoreCase);
  Assert.DoesNotContain("http://evil",sanitized,StringComparison.OrdinalIgnoreCase);
  Assert.DoesNotContain("image",sanitized,StringComparison.OrdinalIgnoreCase);
  Assert.Contains("合格",sanitized,StringComparison.Ordinal);
  Assert.Contains("viewBox",sanitized,StringComparison.Ordinal);
 }
 [Fact]
 public void Invalid_or_unbounded_sources_are_refused_before_rendering()
 {
  Assert.Throws<RuleViolation>(()=>ArtifactSvg.Sanitize(""));
  Assert.Throws<RuleViolation>(()=>ArtifactSvg.Sanitize("<svg"));
  Assert.Throws<RuleViolation>(()=>ArtifactSvg.Sanitize("<div/>"));
  Assert.Throws<RuleViolation>(()=>ArtifactSvg.Sanitize("<svg width=\"10\" height=\"10\"/>"));
  Assert.Throws<RuleViolation>(()=>ArtifactSvg.Sanitize("<svg viewBox=\"0 0 0 10\"/>"));
  Assert.Throws<RuleViolation>(()=>ArtifactSvg.Sanitize("<!DOCTYPE svg [<!ENTITY x SYSTEM 'file:///etc/passwd'>]><svg viewBox='0 0 1 1'>&x;</svg>"));
  var deep=new StringBuilder();
  for(var i=0;i<13;i++)deep.Append("<g>");
  deep.Append("<rect width='1' height='1'/>");
  for(var i=0;i<13;i++)deep.Append("</g>");
  Assert.Throws<RuleViolation>(()=>ArtifactSvg.Sanitize("<svg viewBox='0 0 1 1'>"+deep+"</svg>"));
  var wide=new StringBuilder();
  for(var i=0;i<1200;i++)wide.Append("<rect width='1' height='1'/>");
  Assert.Throws<RuleViolation>(()=>ArtifactSvg.Sanitize("<svg viewBox='0 0 10 10'>"+wide+"</svg>"));
 }
 [Fact]
 public void Rasters_keep_the_requested_width_and_draw_the_packaged_cjk_face()
 {
  var (png,width,height)=ArtifactSvg.Render(Chart,800);
  Assert.Equal(800,width);
  Assert.Equal(400,height);
  Assert.Equal(new byte[]{0x89,0x50,0x4E,0x47},png[..4]);
  using var bitmap=SKBitmap.Decode(png);
  Assert.NotNull(bitmap);
  Assert.Equal(800,bitmap.Width);
  Assert.Equal(400,bitmap.Height);
  Assert.Equal(SKColors.White,bitmap.GetPixel(700,350));
  var red=bitmap.GetPixel(100,80);
  Assert.True(red.Red>200&&red.Green<80&&red.Blue<80,red.ToString());
  var dark=0;
  for(var y=180;y<260;y++)for(var x=320;x<480;x++){var pixel=bitmap.GetPixel(x,y);if(pixel.Red<100&&pixel.Green<100&&pixel.Blue<100)dark++;}
  Assert.True(dark>200,$"随包字体未把中文画进图里：暗色像素 {dark} 个。");
  Assert.Equal(["月度趋势"],ArtifactSvg.Texts(ArtifactSvg.Sanitize(Chart)));
 }
 [Fact]
 public void Image_blocks_are_counted_and_validated_before_storage()
 {
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("标题",[new ArtifactBlock("image","")]).Validate());
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("标题",[new ArtifactBlock("image","说明",Svg:"")]).Validate());
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("标题",[new ArtifactBlock("image","说明",Svg:new string('x',ArtifactContent.MaximumSvgCharacters+1))]).Validate());
  var many=Enumerable.Range(0,ArtifactContent.MaximumImages+1).Select(_=>new ArtifactBlock("image","",Svg:Chart)).ToArray();
  Assert.Throws<RuleViolation>(()=>new ArtifactContent("标题",many).Validate());
  new ArtifactContent("标题",[new ArtifactBlock("image","",Svg:Chart)]).Validate();
  Assert.Throws<RuleViolation>(()=>new HtmlArtifactRenderer().Render("html","report",Snapshot("<svg><text>缺少画布声明</text></svg>")));
 }
 [Fact]
 public void Html_carries_the_raster_inline_without_opening_the_page_to_other_sources()
 {
  var html=Encoding.UTF8.GetString(new HtmlArtifactRenderer().Render("html","report",Snapshot()));
  Assert.Contains("data:image/png;base64,",html,StringComparison.Ordinal);
  Assert.Contains("img-src data:",html,StringComparison.Ordinal);
  Assert.Contains("<figcaption>月度趋势</figcaption>",html,StringComparison.Ordinal);
  Assert.Contains("default-src 'none'",html,StringComparison.Ordinal);
 }
 [Fact]
 public void Word_and_excel_packages_carry_the_raster_and_resolve_its_relationship()
 {
  var snapshot=Snapshot();
  var docx=new WordArtifactRenderer().Render("docx","report",snapshot);
  var word=new OfficeTemplateInspector().Inspect("图示.docx",docx);
  Assert.Single(word.Images);
  using(var package=new ZipArchive(new MemoryStream(docx),ZipArchiveMode.Read))
  {
   Assert.NotNull(package.GetEntry("word/media/figure1.png"));
   var document=XDocument.Parse(Read(package.GetEntry("word/document.xml")!));
   var blip=document.Descendants(A+"blip").Single();
   Assert.Equal("rIdImg1",(string?)blip.Attribute(R+"embed"));
   var rels=XDocument.Parse(Read(package.GetEntry("word/_rels/document.xml.rels")!));
   Assert.Contains(rels.Descendants().Attributes("Target"),target=>target.Value=="media/figure1.png");
  }
  var xlsx=new ExcelArtifactRenderer().Render("xlsx","report",snapshot);
  var excel=new OfficeTemplateInspector().Inspect("图示.xlsx",xlsx);
  Assert.Single(excel.Images);
  using(var package=new ZipArchive(new MemoryStream(xlsx),ZipArchiveMode.Read))
  {
   Assert.NotNull(package.GetEntry("xl/media/figure1.png"));
   var sheet=XDocument.Parse(Read(package.GetEntry("xl/worksheets/sheet1.xml")!));
   Assert.NotEmpty(sheet.Descendants(S+"drawing"));
   var drawing=XDocument.Parse(Read(package.GetEntry("xl/drawings/drawing1.xml")!));
   Assert.NotEmpty(drawing.Descendants(D+"oneCellAnchor"));
   Assert.NotEmpty(drawing.Descendants(A+"blip"));
  }
 }
 [Fact]
 public void Pdf_embeds_the_raster_and_keeps_the_caption_in_the_text_layer()
 {
  var bytes=new PdfArtifactRenderer().Render("pdf","report",Snapshot());
  Assert.Contains("/Subtype /Image",Encoding.Latin1.GetString(bytes),StringComparison.Ordinal);
  using var pdf=PdfDocument.Open(new MemoryStream(bytes));
  var text=ContentOrderTextExtractor.GetText(pdf.GetPage(1));
  Assert.Contains("月度趋势",text,StringComparison.Ordinal);
  Assert.Contains("不是业务单据",text,StringComparison.Ordinal);
 }
 static string Read(ZipArchiveEntry entry)
 {
  using var stream=entry.Open();using var reader=new StreamReader(stream,Encoding.UTF8);
  return reader.ReadToEnd();
 }
}
