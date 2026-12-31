using MonoFlow.Application;
using MonoFlow.Domain;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
namespace MonoFlow.Infrastructure;
public sealed class PdfKnowledgeExtractor:IKnowledgePdfExtractor
{
 public KnowledgeExtraction Extract(byte[] bytes)
 {
  KnowledgeService.Validate("source.pdf",bytes);
  try{
   using var doc=PdfReadDocument.Open(bytes,out _);
   if(doc.IsEncrypted)throw new RuleViolation("pdf_encrypted");
   if(doc.NumberOfPages is <1 or >100)throw new RuleViolation("extraction_limit");
   var form=doc.TryGetForm(out _);
   List<KnowledgeSection> sections=[];var total=0;
   foreach(var page in doc.GetPages()){
    var text=ContentOrderTextExtractor.GetText(page).Replace("\r\n","\n").Trim();
    var visual=form||page.Paths.Count>0||page.GetAnnotations().Any(a=>a.Type!=UglyToad.PdfPig.Annotations.AnnotationType.Link);
    // 这个回退提取器没有 OCR：有文字层就按文字层提取，没有文字层才要求 OCR。
    if(string.IsNullOrWhiteSpace(text)){if(page.NumberOfImages>0||visual)throw new RuleViolation("pdf_requires_ocr");continue;}
    if(text.Contains('\uFFFD')||text.Any(c=>char.IsControl(c)&&c is not('\n' or '\r' or '\t')))throw new RuleViolation("pdf_text_encoding");
    total+=text.Length;if(total>200000)throw new RuleViolation("extraction_limit");
    sections.Add(new($"PDF · page {page.Number}",text));
   }
   if(sections.Count==0)throw new RuleViolation("empty_text");
   return new("pdfpig-0.1.14-text-v1",sections);
  }catch(RuleViolation){throw;}
  catch(Exception ex)when(ex.GetType().Name.Contains("Encrypted")||ex.GetType().Name.Contains("Password")){throw new RuleViolation("pdf_encrypted");}
  catch(Exception){throw new RuleViolation("pdf_invalid");}
 }
}
