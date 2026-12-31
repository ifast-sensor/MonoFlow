using MonoFlow.Application;
using MonoFlow.Domain;
using SkiaSharp;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
namespace MonoFlow.Infrastructure;

// Whole-page OCR avoids duplicated native/image text. Graphics/forms still require review.
public sealed class KnowledgeVisualExtractor(ILocalPageOcrService ocr,Func<int,byte[]?>? readPage=null,Action<int,byte[]>? savePage=null,bool conversation=false)
{
 public const string Rule="pdfpig-0.1.14-ppocrv5-mobile-v1";
 readonly LocalOcrQualityGate gate=new();
 public const string PageProfile="pdfpig-0.1.14-ppocrv5-mobile-v2-dpi200-rot4-quality90-70-native-cover";
 public KnowledgeExtraction Extract(string name,byte[] bytes,Action<KnowledgeExtractionProgress>? progress=null)
 {
  List<KnowledgeSection> sections=[];var next=1;KnowledgeSliceResult slice;
  do{slice=ExtractSlice(name,bytes,next,p=>{sections.AddRange(p.Sections);progress?.Invoke(new(p.Page,p.Total));});next=slice.LastPage+1;}while(slice.LastPage<slice.Total&&(conversation?!slice.NeedsReview:true));
  if(sections.Count==0)throw new RuleViolation("empty_text");if(sections.Sum(s=>s.Text.Length)>200000)throw new RuleViolation("extraction_limit");
  return new(sections.Any(s=>s.Ocr is not null)?Rule:"pdfpig-0.1.14-text-v1",sections,slice.NeedsReview);
 }
 public KnowledgeSliceResult ExtractSlice(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> pageResult)
 {
  if(startPage is <1 or >100)throw new RuleViolation("invalid_structure");var watch=System.Diagnostics.Stopwatch.StartNew();
  KnowledgeService.Validate(name,bytes);
  if(Path.GetExtension(name).ToLowerInvariant()!=".pdf"){
   if(startPage!=1)throw new RuleViolation("invalid_structure");var section=Recognize(bytes,"Image · page 1") with{Page=1};pageResult(new(1,1,[section]));return new(1,1,section.Ocr!.NeedsReview);
  }
  try{
   using var doc=PdfReadDocument.Open(bytes,out var readBytes);
   if(doc.IsEncrypted)throw new RuleViolation("pdf_encrypted");if(doc.NumberOfPages is <1 or >100)throw new RuleViolation("extraction_limit");var form=doc.TryGetForm(out _);
   if(startPage>doc.NumberOfPages)throw new RuleViolation("invalid_structure");var last=startPage-1;var review=false;
   for(var number=startPage;number<=Math.Min(doc.NumberOfPages,startPage+(conversation?DocumentReadLimits.ConversationSlicePages-1:1));number++){
    var page=doc.GetPage(number);List<KnowledgeSection> sections=[];
    var visual=form||page.Paths.Count>0||page.GetAnnotations().Any(a=>a.Type!=UglyToad.PdfPig.Annotations.AnnotationType.Link);
    var text=ContentOrderTextExtractor.GetText(page).Replace("\r\n","\n").Trim();var badEncoding=text.Contains('\uFFFD')||text.Any(c=>char.IsControl(c)&&c is not('\n' or '\r' or '\t'));
    var location=$"PDF · page {page.Number}";
    // 知识通道优先采用文字层：矢量图形、图片和表单不再让整份 PDF 判为不可提取；
    // 只有文字层缺失或编码损坏的页面才需要 OCR，图示由预览原件核对。
    var needsOcr=badEncoding||(conversation?page.NumberOfImages>0||visual:string.IsNullOrWhiteSpace(text)&&(page.NumberOfImages>0||visual));
    if(needsOcr){
     DocumentPageRenderer.ValidatePdfDimensions((double)page.Width,(double)page.Height);
     var raster=readPage?.Invoke(page.Number);
     if(raster is null){raster=DocumentPageRenderer.RenderPdfPage(readBytes,page.Number,doc.NumberOfPages,(double)page.Width,(double)page.Height,conversation).Data;savePage?.Invoke(page.Number,raster);}
     var recognized=Recognize(raster,location);
     // A high confidence score cannot justify dropping an existing readable text layer.
     if(!badEncoding&&!string.IsNullOrWhiteSpace(text)&&!NativeCovered(text,recognized.Text))recognized=recognized with{Ocr=recognized.Ocr! with{NeedsReview=true,Reason="native_mismatch"}};
     if(visual)recognized=recognized with{Ocr=recognized.Ocr! with{NeedsReview=true,Reason="visual_layout"}};
     sections.Add(recognized with{Page=page.Number});
    }else if(!string.IsNullOrWhiteSpace(text))sections.Add(new(location,text){Page=page.Number});
    if(sections.Sum(s=>s.Text.Length)>200000)throw new RuleViolation("extraction_limit");last=page.Number;review|=sections.Any(s=>s.Ocr?.NeedsReview==true);pageResult(new(page.Number,doc.NumberOfPages,sections));if(watch.Elapsed>=TimeSpan.FromSeconds(20)||(!conversation&&review))break;
   }
   return new(doc.NumberOfPages,last,review);
  }catch(RuleViolation){throw;}
  catch(Exception ex)when(ex.GetType().Name.Contains("Encrypted")||ex.GetType().Name.Contains("Password")){throw new RuleViolation("pdf_encrypted");}
  catch(Exception){throw new RuleViolation("pdf_invalid");}
 }
 static bool NativeCovered(string native,string recognized)
 {
  static string Normalize(string value)=>new string(value.Where(c=>!char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
  var actual=Normalize(recognized);return native.Split('\n').Where(l=>!string.IsNullOrWhiteSpace(l)).All(l=>actual.Contains(Normalize(l),StringComparison.Ordinal));
 }
 KnowledgeSection Recognize(byte[] bytes,string location)
 {
  using var source=DocumentPageRenderer.DecodeImage(bytes);
  LocalPageOcrResult? best=null;LocalOcrQualityDecision? decision=null;var rotation=0;
  foreach(var angle in new[]{0,90,180,270}){
   using var rotated=new SKBitmap(angle%180==0?source.Width:source.Height,angle%180==0?source.Height:source.Width);
   using(var canvas=new SKCanvas(rotated)){canvas.Clear(SKColors.White);canvas.Translate(rotated.Width/2f,rotated.Height/2f);canvas.RotateDegrees(angle);canvas.DrawBitmap(source,-source.Width/2f,-source.Height/2f);}
   using var data=rotated.Encode(SKEncodedImageFormat.Png,100);
   var result=ocr.RecognizeAsync(new("page",1,1,"page","image/png",data.ToArray())).GetAwaiter().GetResult();
   if(result.Status==LocalPageOcrStatus.Unavailable)throw new RuleViolation("ocr_unavailable");if(result.Status!=LocalPageOcrStatus.Succeeded)throw new RuleViolation("ocr_failed");
   var quality=gate.Evaluate(result,new());
   if(best is null||quality.Accepted||result.AverageConfidence>best.AverageConfidence){best=result;decision=quality;rotation=angle;}
   if(quality.Accepted)break;
  }
  if(best is null||decision is null)throw new RuleViolation("ocr_failed");if(best.Lines.Count>500||best.Text.Length>200000)throw new RuleViolation("extraction_limit");
  var reason=decision.Accepted?"":best.Text.Count(c=>!char.IsWhiteSpace(c))<10?"insufficient_text":best.AverageConfidence<.90||best.MinimumConfidence<.70?"low_confidence":"complex_layout";
  var evidence=new KnowledgeOcrPage(PpOcrV5OnnxPageOcrService.ModelName,best.PageWidth,best.PageHeight,rotation,!decision.Accepted,reason,best.Lines.Select(l=>new KnowledgeOcrLine(l.Text,l.Confidence,l.Box.Left,l.Box.Top,l.Box.Right,l.Box.Bottom)).ToArray());
  return new(location,best.Text,"",evidence);
 }
}
