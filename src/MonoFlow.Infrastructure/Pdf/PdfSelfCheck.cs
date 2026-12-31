using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
// A written file is read back before it is kept. Skipped a check, the real failure mode is silent: an
// over-long line vanishes from the file instead of drawing outside the page, and an unshipped glyph comes
// back as a NUL in the text layer. Each gate caught one of those in the probe round.
public static class PdfSelfCheck
{
 public static void Verify(byte[] bytes,IReadOnlyList<string> written,int measuredOverflow)
 {
  var failures=new List<string>();
  if(measuredOverflow>0)failures.Add($"排版阶段有 {measuredOverflow} 处内容宽于可写区域");
  var expected=new SortedDictionary<int,int>();
  foreach(var value in written)foreach(var rune in value.EnumerateRunes())
   if(!string.IsNullOrWhiteSpace(rune.ToString()))expected[rune.Value]=expected.GetValueOrDefault(rune.Value)+1;
  int letters=0,outOfPage=0,expectedCount=expected.Values.Sum();
  var actual=new SortedDictionary<int,int>();
  var text=new StringBuilder();
  using(var document=PdfDocument.Open(new MemoryStream(bytes)))
  {
   if(document.NumberOfPages<1)failures.Add("读不回任何页面");
   foreach(var page in document.GetPages())
   {
    text.Append(ContentOrderTextExtractor.GetText(page)).Append('\n');
    foreach(var letter in page.Letters)
    {
     if(string.IsNullOrWhiteSpace(letter.Value))continue;
     letters++;
     var box=letter.BoundingBox;
     // Past the margin is only reported by the sheet itself; what matters here is a glyph off the paper,
     // which is the way an over-wide line actually fails: it disappears rather than spilling out.
     if(box.Left<-0.5||box.Right>page.Width+0.5||box.Bottom<-0.5||box.Top>page.Height+0.5){outOfPage++;continue;}
     foreach(var rune in letter.Value.EnumerateRunes())actual[rune.Value]=actual.GetValueOrDefault(rune.Value)+1;
    }
   }
  }
  var raw=text.ToString();
  // Out of page is fatal; past the margin only means the file is tighter than the sheet intends.
  if(outOfPage>0)failures.Add($"有 {outOfPage} 个字形落在页面之外");
  if(letters<expectedCount)failures.Add($"应写 {expectedCount} 个字形，文件里只读回 {letters} 个");
  var wrong=expected.Where(pair=>actual.GetValueOrDefault(pair.Key)<pair.Value)
   .Select(pair=>char.ConvertFromUtf32(pair.Key)+"(需"+pair.Value+"得"+actual.GetValueOrDefault(pair.Key)+")").Take(8).ToArray();
  if(wrong.Length>0)failures.Add("文本层字符与应写不一致："+string.Join(" ",wrong));
  var broken=raw.Count(code=>code is '\0' or '\uFFFD');
  if(broken>0)failures.Add($"文本层有 {broken} 处缺字位");
  if(failures.Count>0)throw new RuleViolation("PDF 自检未通过："+string.Join("；",failures)+"。请缩减内容宽度或联系部署管理员核对字体。");
 }
}
