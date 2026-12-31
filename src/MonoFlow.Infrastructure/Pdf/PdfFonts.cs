using SkiaSharp;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
// One shipped tier (Noto Sans SC subset, OFL) is used instead of a system family: the deployment target has
// no CJK font guarantee. Skia's PDF backend embeds whole faces without subsetting, so a file costs megabytes
// regardless of page count, which is why the tier is fixed here and not configurable.
public sealed class PdfFontSet:IDisposable
{
 const string Folder="Pdf/Fonts";
 readonly Dictionary<string,SKTypeface> faces=[];
 public static string PathOf(string face)=>System.IO.Path.Combine(AppContext.BaseDirectory,Folder,face+"-subset2.ttf");
 public static bool AssetsPresent()=>System.IO.File.Exists(PathOf("NotoSansSC-Regular"))&&System.IO.File.Exists(PathOf("NotoSansSC-Bold"));
 public SKTypeface Face(string name)
 {
  if(!faces.TryGetValue(name,out var face))
  {
   face=SKTypeface.FromFile(PathOf(name))??throw new RuleViolation("PDF 字体无法加载。");
   faces[name]=face;
  }
  return face;
 }
 // Preflight before drawing: an absent glyph becomes a blank in the file, which is worse than refusing.
 public void Preflight(IEnumerable<string> texts)
 {
  var regular=Face("NotoSansSC-Regular");
  var missing=new SortedSet<int>();
  foreach(var text in texts)foreach(var rune in text.EnumerateRunes())
   if(!char.IsWhiteSpace((char)rune.Value)&&regular.GetGlyph(rune.Value)==0)missing.Add(rune.Value);
  if(missing.Count>0)throw new RuleViolation("文件含有随包字体不支持的字符，无法生成 PDF："
   +string.Join(" ",missing.Take(12).Select(code=>char.ConvertFromUtf32(code)))+(missing.Count>12?" 等":"")+"。");
 }
 public void Dispose(){foreach(var face in faces.Values)face.Dispose();faces.Clear();}
}
