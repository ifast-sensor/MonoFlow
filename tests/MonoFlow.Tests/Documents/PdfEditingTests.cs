using System.Text;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using SkiaSharp;
using UglyToad.PdfPig;
using Xunit;
namespace MonoFlow.Tests;

public sealed class PdfEditingTests
{
 internal static IPdfEditor Editor(int timeout=90)=>new IsolatedKnowledgePdfExtractor(Environment.ProcessPath!,typeof(MonoFlow.Web.KnowledgeWorker).Assembly.Location,timeout);
 internal static byte[] Source()
 {
  using var output=new MemoryStream();using var doc=SKDocument.CreatePdf(output);
  using var face=SKTypeface.FromFile(PdfFontSet.PathOf("NotoSansSC-Regular"));using var font=new SKFont(face,14);using var paint=new SKPaint{Color=SKColors.Black,IsAntialias=true};
  var canvas=doc.BeginPage(595,842);
  canvas.DrawText("交货日期：2026-10-26",50,80,SKTextAlign.Left,font,paint);
  canvas.DrawText("设备型号：J20",50,120,SKTextAlign.Left,font,paint);
  canvas.DrawText("保持不变的数量：30",50,180,SKTextAlign.Left,font,paint);doc.EndPage();
  canvas=doc.BeginPage(595,842);canvas.DrawText("第二页：包装说明",50,80,SKTextAlign.Left,font,paint);doc.EndPage();doc.Close();return output.ToArray();
 }
 static byte[] AnnotatedSource(string subtype="Link")
 {
  using var output=new MemoryStream();
  void Write(string value)=>output.Write(Encoding.ASCII.GetBytes(value));
  var offsets=new List<long>();
  void Object(string body){offsets.Add(output.Position);Write($"{offsets.Count} 0 obj\n{body}\nendobj\n");}
  Write("%PDF-1.7\n");
  Object("<< /Type /Catalog /Pages 2 0 R >>");
  Object("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
  Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R /Annots [6 0 R] >>");
  const string content="BT /F1 14 Tf 50 762 Td (Specification: J20) Tj ET";
  Object($"<< /Length {content.Length} >>\nstream\n{content}\nendstream");
  Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
  Object(subtype=="Link"
   ?"<< /Type /Annot /Subtype /Link /Rect [50 740 300 780] /Border [0 0 0] /A << /S /URI /URI (https://example.com) >> >>"
   :"<< /Type /Annot /Subtype /Text /Rect [50 740 300 780] /Contents (note) >>");
  var xref=output.Position;
  Write($"xref\n0 {offsets.Count+1}\n0000000000 65535 f \n");
  foreach(var offset in offsets)Write($"{offset:D10} 00000 n \n");
  Write($"trailer\n<< /Size {offsets.Count+1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
  return output.ToArray();
 }
 [Fact]
 public async Task Pdf_edit_worker_replaces_chinese_and_preserves_other_pages()
 {
  var editor=Editor();var source=Source();var inspection=await editor.InspectAsync(source,1,0,default);
  Assert.Equal(2,inspection.TotalPages);Assert.Contains("replace_text",inspection.Capabilities);
  var block=Assert.Single(inspection.Blocks,b=>b.Text.Contains("设备型号"));
  var result=await editor.EditAsync(source,new([new(1,[block.ObjectId],block.Text,"设备型号：J30（升级版）")]),default);
  using var pdf=PdfDocument.Open(result.Data);Assert.Contains("设备型号：J30（升级版）",pdf.GetPage(1).Text);Assert.Contains("保持不变的数量：30",pdf.GetPage(1).Text);Assert.Equal(2,result.PageCount);
  Assert.Contains("第二页：包装说明",pdf.GetPage(2).Text);using var original=PdfDocument.Open(source);Assert.Contains("设备型号：J20",original.GetPage(1).Text);
 }
 [Fact]
 public async Task Pdf_with_link_annotations_is_editable_and_keeps_the_link()
 {
  // 目录链接是普通 Link 标注：它不参与文字排版，不能因为它把整份手册判成只读。
  var editor=Editor();var source=AnnotatedSource();var inspection=await editor.InspectAsync(source,1,0,default);
  Assert.Contains("replace_text",inspection.Capabilities);
  var block=Assert.Single(inspection.Blocks,b=>b.Text.Contains("Specification"));
  var result=await editor.EditAsync(source,new([new(1,[block.ObjectId],block.Text,"Specification: J30")]),default);
  using var pdf=PdfDocument.Open(result.Data);
  Assert.Contains("Specification: J30",pdf.GetPage(1).Text);
  Assert.Contains(pdf.GetPage(1).GetAnnotations(),a=>a.Type==UglyToad.PdfPig.Annotations.AnnotationType.Link);
  using var selected=PdfDocument.Open((await editor.EditAsync(source,new([], [1]),default)).Data);
  Assert.Contains(selected.GetPage(1).GetAnnotations(),a=>a.Type==UglyToad.PdfPig.Annotations.AnnotationType.Link);
 }
 [Fact]
 public async Task Pdf_with_other_annotations_stays_read_only()
 {
  var source=AnnotatedSource("Text");var inspection=await Editor().InspectAsync(source,1,0,default);
  Assert.Empty(inspection.Capabilities);
  Assert.Equal("pdf_unsupported",(await Assert.ThrowsAsync<RuleViolation>(()=>Editor().EditAsync(source,new([], [1]),default))).Code);
 }
 [Fact]
 public async Task Pdf_select_pages_preserves_text_and_requested_order_including_duplicates()
 {
  var result=await Editor().EditAsync(Source(),new([], [2,1,2]),default);using var pdf=PdfDocument.Open(result.Data);
  Assert.Equal(3,result.PageCount);Assert.Contains("第二页",pdf.GetPage(1).Text);Assert.Contains("设备型号",pdf.GetPage(2).Text);Assert.Equal(pdf.GetPage(1).Text,pdf.GetPage(3).Text);
 }
 [Theory]
 [InlineData("stale","pdf_stale_text")]
 [InlineData("overflow","pdf_text_overflow")]
 [InlineData("glyph","pdf_missing_glyph")]
 [InlineData("duplicate","pdf_parameters")]
 [InlineData("newline","pdf_parameters")]
 public async Task Pdf_edit_rejects_invalid_changes(string kind,string code)
 {
  var editor=Editor();var source=Source();var before=source.ToArray();var block=(await editor.InspectAsync(source,1,0,default)).Blocks.Single(b=>b.Text.Contains("设备型号"));
  var edit=new PdfTextEdit(1,[block.ObjectId],kind=="stale"?"错误原文":block.Text,kind switch{"overflow"=>new string('量',500),"glyph"=>"设备型号：🦄","newline"=>"两行\n文字",_=>"设备型号：J30"});
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(source,new(kind=="duplicate"?[edit,edit]:[edit]),default));Assert.Equal(code,error.Code);Assert.Equal(before,source);
 }
 [Fact]
 public async Task Pdf_edit_rejects_forms_and_invalid_page_selection()
 {
  var source=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","knowledge-form.pdf"));var editor=Editor();
  var inspection=await editor.InspectAsync(source,1,0,default);Assert.Empty(inspection.Capabilities);
  Assert.Equal("pdf_unsupported",(await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(source,new([], [1]),default))).Code);
  Assert.Equal("pdf_page_range",(await Assert.ThrowsAsync<RuleViolation>(()=>editor.EditAsync(Source(),new([], [3]),default))).Code);
 }
 [Fact]
 public async Task Pdf_worker_timeout_and_cancellation_leave_no_source_directory()
 {
  if(OperatingSystem.IsWindows())return;
  var script=Path.Combine(Path.GetTempPath(),"pdf-edit-timeout-"+Guid.NewGuid()+".sh");var marker=script+".path";
  try{
   File.WriteAllText(script,"printf '%s' \"$2\" > '"+marker+"'\nsleep 10\n");
   var editor=new IsolatedKnowledgePdfExtractor("/bin/sh",script,1);
   Assert.Equal("pdf_timeout",(await Assert.ThrowsAsync<RuleViolation>(()=>editor.InspectAsync(Source(),1,0,default))).Code);
   Assert.False(Directory.Exists(File.ReadAllText(marker)));
   using var cancel=new CancellationTokenSource();cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Editor().InspectAsync(Source(),1,0,cancel.Token));
  }finally{File.Delete(script);File.Delete(marker);}
 }
}
