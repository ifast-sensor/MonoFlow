using System.Runtime.InteropServices;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using UglyToad.PdfPig;
using static MonoFlow.Infrastructure.PdfEditNative;
namespace MonoFlow.Infrastructure;

internal sealed record PdfWorkerRequest(int Page,int Offset,PdfEditPlan? Plan);
internal sealed record PdfWorkerResponse(PdfInspection? Inspection,int PageCount,string Error,string Message);

// 此入口在独立进程内执行；失败时不会将临时结果交给应用层。
public static class PdfEditWorker
{
 public static int Run(string directory)
 {
  var initialized=false;
  try{
   var source=Path.Combine(directory,"input.pdf");if(new FileInfo(source).Length>20*1024*1024)throw PdfEditDocument.Error("pdf_limit","PDF 处理暂支持 20 MB 以内的文件。");
   var requestPath=Path.Combine(directory,"request.json");if(new FileInfo(requestPath).Length>200000)throw PdfEditDocument.Error("pdf_limit","PDF 修改参数过多。");
   var request=JsonSerializer.Deserialize<PdfWorkerRequest>(File.ReadAllText(requestPath))??throw new InvalidOperationException();
   FPDF_InitLibrary();initialized=true;using var pdf=new PdfEditDocument(source);
   var unsupported=pdf.Unsupported();
   if(request.Plan is null){
    if(request.Offset<0||request.Offset>20000)throw PdfEditDocument.Error("pdf_parameters","文字块起始位置无效。");
    var objects=pdf.Objects(request.Page);var page=pdf.Page(request.Page);
    var inspection=new PdfInspection(request.Page,pdf.Count,FPDF_GetPageWidthF(page),FPDF_GetPageHeightF(page),request.Offset,objects.Count,
     objects.Skip(request.Offset).Take(80).Select(o=>new PdfTextBlock(o.Index,o.Text,o.Bounds,o.Size,unsupported.Length==0&&o.Editable)).ToArray(),
     unsupported.Length>0?[]:objects.Any(o=>o.Editable)?["replace_text","select_pages"]:["select_pages"],
     unsupported.Length>0?unsupported:"文字替换支持同一行普通水平文字；使用随包中文字体，修改处字形可能变化。保存后仍须通过完整性校验。选页生成独立副本，不保留文档级书签。扫描页只能选页。");
    Console.Write(JsonSerializer.Serialize(new PdfWorkerResponse(inspection,pdf.Count,"","")));return 0;
   }
   if(unsupported.Length>0)throw PdfEditDocument.Error("pdf_unsupported",unsupported);
   var plan=request.Plan;Validate(plan,pdf.Count);
   var areas=new Dictionary<int,List<PdfBounds>>();
   if(plan.Edits.Count>0){
    pdf.PrepareFont(string.Concat(plan.Edits.Select(e=>e.Text)));
    foreach(var edit in plan.Edits.OrderBy(e=>e.Page).ThenByDescending(e=>e.ObjectIds.Min())){
     if(!areas.TryGetValue(edit.Page,out var list))areas[edit.Page]=list=[];list.Add(pdf.Replace(edit));
    }
   }
   var path=Path.Combine(directory,"output.pdf");
   var selected=plan.Pages??Enumerable.Range(1,pdf.Count).ToArray();
   if(plan.Pages is null)pdf.Save(path);
   else{
    pdf.Generate();using var target=new PdfEditDocument(null);
    if(FPDF_ImportPagesByIndex(target.Handle,pdf.Handle,selected.Select(n=>n-1).ToArray(),new CULong((nuint)selected.Length),0)==0)throw PdfEditDocument.Error("pdf_invalid","PDF 选页失败。");
    target.Save(path);
   }
   using var before=new PdfEditDocument(source);using var after=new PdfEditDocument(path);
   Verify(before,after,source,path,selected,areas,plan.Edits);
   Console.Write(JsonSerializer.Serialize(new PdfWorkerResponse(null,selected.Length,"","")));return 0;
  }catch(RuleViolation ex){Console.Write(JsonSerializer.Serialize(new PdfWorkerResponse(null,0,ex.Code,ex.Message)));return 0;}
  catch(Exception){Console.Write(JsonSerializer.Serialize(new PdfWorkerResponse(null,0,"pdf_invalid","PDF 处理失败，未保存修改结果。")));return 0;}
  finally{if(initialized)FPDF_DestroyLibrary();}
 }
 static void Validate(PdfEditPlan plan,int pages)
 {
  if(plan.Edits is null||plan.Edits.Count>30||plan.Edits.Count==0&&plan.Pages is null)throw PdfEditDocument.Error("pdf_parameters","请提供文字修改或输出页码，单次最多修改 30 处。");
  if(plan.Pages is not null&&(plan.Pages.Length is <1 or >100||plan.Pages.Any(n=>n<1||n>pages)))throw PdfEditDocument.Error("pdf_page_range","输出页码无效，最多 100 页。");
  var seen=new HashSet<(int,int)>();
  foreach(var edit in plan.Edits){
   if(edit.Page<1||edit.Page>pages||plan.Pages is not null&&!plan.Pages.Contains(edit.Page))throw PdfEditDocument.Error("pdf_page_range","修改页必须在输出页码中。");
   if(edit.ObjectIds is null||edit.ObjectIds.Length is <1 or >20||edit.ObjectIds.Any(i=>i<0||!seen.Add((edit.Page,i)))||!edit.ObjectIds.SequenceEqual(Enumerable.Range(edit.ObjectIds[0],edit.ObjectIds.Length)))throw PdfEditDocument.Error("pdf_parameters","文字块须为连续的 objectId，按升序填写且不能重复修改。");
   if(string.IsNullOrWhiteSpace(edit.ExpectedText)||edit.ExpectedText.Length>4000||string.IsNullOrWhiteSpace(edit.Text)||edit.Text.Length>1000||edit.Text.Any(char.IsControl)||edit.Text==edit.ExpectedText)throw PdfEditDocument.Error("pdf_parameters","替换文字须为不同于原文的非空单行文字，最多 1000 字。");
  }
 }
 // 重新打开结果，并用独立解析器核对文字、逐页检查编辑区域以外的像素。
 static void Verify(PdfEditDocument before,PdfEditDocument after,string original,string output,int[] selected,Dictionary<int,List<PdfBounds>> areas,IReadOnlyList<PdfTextEdit> edits)
 {
  if(after.Count!=selected.Length)throw Changed("页数");
  using var sourceText=PdfDocument.Open(original);using var targetText=PdfDocument.Open(output);
  for(var i=0;i<selected.Length;i++){
   var sourcePage=selected[i];var allowed=areas.GetValueOrDefault(sourcePage)??[];
   using var a=before.Render(sourcePage);using var b=after.Render(i+1);
   if(a.Width!=b.Width||a.Height!=b.Height)throw Changed("页面尺寸");
   var left=new byte[a.ByteCount];var right=new byte[b.ByteCount];Marshal.Copy(a.GetPixels(),left,0,left.Length);Marshal.Copy(b.GetPixels(),right,0,right.Length);
   var width=FPDF_GetPageWidthF(before.Page(sourcePage));var height=FPDF_GetPageHeightF(before.Page(sourcePage));
   for(var y=0;y<a.Height;y++)for(var x=0;x<a.Width;x++){
    var offset=y*a.RowBytes+x*4;if(left.AsSpan(offset,4).SequenceEqual(right.AsSpan(offset,4)))continue;
    var px=(x+0.5f)*width/a.Width;var py=height-(y+0.5f)*height/a.Height;
    if(!allowed.Any(r=>px>=r.Left-1&&px<=r.Right+1&&py>=r.Bottom-1&&py<=r.Top+1))throw Changed("未修改区域图像");
   }
   static string Normalize(string text)=>string.Concat(text.Where(c=>!char.IsWhiteSpace(c)));
   var oldPage=sourceText.GetPage(sourcePage);var newPage=targetText.GetPage(i+1);
   UglyToad.PdfPig.Content.Letter[] Unchanged(UglyToad.PdfPig.Content.Page page)=>page.Letters
    .Where(l=>!string.IsNullOrWhiteSpace(l.Value)&&!allowed.Any(r=>PdfEditDocument.Intersects(r,new((float)l.BoundingBox.Left,(float)l.BoundingBox.Bottom,(float)l.BoundingBox.Right,(float)l.BoundingBox.Top))))
    .OrderBy(l=>l.Value,StringComparer.Ordinal).ThenBy(l=>Math.Round(l.BoundingBox.Left)).ThenBy(l=>Math.Round(l.BoundingBox.Bottom)).ToArray();
   var oldLetters=Unchanged(oldPage);var newLetters=Unchanged(newPage);
   // PDF 数字重写有微小浮点误差；文字与实际像素仍须一致。
   if(oldLetters.Length!=newLetters.Length||oldLetters.Zip(newLetters).Any(pair=>pair.First.Value!=pair.Second.Value||Math.Abs(pair.First.BoundingBox.Left-pair.Second.BoundingBox.Left)>0.05||Math.Abs(pair.First.BoundingBox.Bottom-pair.Second.BoundingBox.Bottom)>0.05))throw Changed("未修改文字");
   foreach(var edit in edits.Where(e=>e.Page==sourcePage))if(!Normalize(newPage.Text).Contains(Normalize(edit.Text),StringComparison.Ordinal))throw Changed("替换文字");
  }
 }
 static RuleViolation Changed(string part)=>PdfEditDocument.Error("pdf_verification_failed",$"{part}校验未通过，未保存结果。可缩小修改范围，或根据源文档重新生成。");
}
