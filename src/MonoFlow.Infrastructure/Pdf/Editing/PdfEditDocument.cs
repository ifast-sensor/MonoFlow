using System.Runtime.InteropServices;
using System.Text;
using MonoFlow.Application;
using MonoFlow.Domain;
using SkiaSharp;
using static MonoFlow.Infrastructure.PdfEditNative;
namespace MonoFlow.Infrastructure;

// 原件始终只读；对象位置、原文和替换边界全部在工作进程内重新核对。
internal sealed class PdfEditDocument:IDisposable
{
 internal sealed record TextObject(int Index,IntPtr Handle,string Text,PdfBounds Bounds,PdfMatrix Matrix,float Size,bool Editable);
 internal IntPtr Handle{get;}
 readonly Dictionary<int,IntPtr> pages=[];
 readonly HashSet<int> dirty=[];
 IntPtr font;
 internal int Count=>FPDF_GetPageCount(Handle);
 internal PdfEditDocument(string? path)
 {
  Handle=path is null?FPDF_CreateNewDocument():FPDF_LoadDocument(path,null);
  if(Handle==IntPtr.Zero)throw Error("pdf_invalid","无法读取 PDF，可能已损坏或需要密码。");
 }
 internal static RuleViolation Error(string code,string message)=>new(message,code);
 internal IntPtr Page(int number)
 {
  if(number<1||number>Count)throw Error("pdf_page_range","PDF 页码超出范围。");
  if(!pages.TryGetValue(number,out var page)){
   page=FPDF_LoadPage(Handle,number-1);if(page==IntPtr.Zero)throw Error("pdf_invalid","无法读取 PDF 页面。");pages[number]=page;
   var w=FPDF_GetPageWidthF(page);var h=FPDF_GetPageHeightF(page);
   if(!float.IsFinite(w)||!float.IsFinite(h)||w<1||h<1||w>4000||h>4000||w*h>5000000)throw Error("pdf_limit","PDF 页面尺寸过大。");
  }
  return page;
 }
 internal string Unsupported()
 {
  if(Count is <1 or >100)return "仅支持 1～100 页的 PDF。";
  if(FPDF_GetSecurityHandlerRevision(Handle)!=-1)return "加密 PDF 暂不支持修改。";
  if(FPDF_GetSignatureCount(Handle)!=0)return "带数字签名的 PDF 暂不支持修改。";
  if(FPDF_GetFormType(Handle)!=0)return "交互表单暂不支持修改。";
  // 目录和网址链接是普通页面标注，不参与文字排版，保存时随页面一起保留；其余批注仍会改动页面。
  for(var n=1;n<=Count;n++)
  {
   var page=Page(n);var annotations=FPDFPage_GetAnnotCount(page);
   for(var i=0;i<annotations;i++)
   {
    var annot=FPDFPage_GetAnnot(page,i);
    if(annot==IntPtr.Zero)return "含非链接批注或交互控件的 PDF 暂不支持修改。";
    var subtype=FPDFAnnot_GetSubtype(annot);
    FPDFPage_CloseAnnot(annot);
    if(subtype!=2)return "含非链接批注或交互控件的 PDF 暂不支持修改。";
   }
  }
  return "";
 }
 internal List<TextObject> Objects(int number)
 {
  var page=Page(number);var textPage=FPDFText_LoadPage(page);if(textPage==IntPtr.Zero)throw Error("pdf_invalid","无法读取 PDF 文字。");
  try{
   var count=FPDFPage_CountObjects(page);if(count>20000)throw Error("pdf_limit","PDF 页面对象过多。");
   var result=new List<TextObject>();var total=0;
   for(var i=0;i<count;i++){
    var obj=FPDFPage_GetObject(page,i);if(FPDFPageObj_GetType(obj)!=1)continue;
    var len=FPDFTextObj_GetText(obj,textPage,null,new CULong(0)).Value;
    if(len>100000||(nuint)total+len>400000)throw Error("pdf_limit","PDF 页面文字过多。");total+=(int)len;
    var bytes=new byte[(int)len];FPDFTextObj_GetText(obj,textPage,bytes,new CULong((nuint)bytes.Length));
    var text=Encoding.Unicode.GetString(bytes).TrimEnd('\0');
    var matrixOk=FPDFPageObj_GetMatrix(obj,out var m)!=0;var sizeOk=FPDFTextObj_GetFontSize(obj,out var size)!=0;
    var editable=matrixOk&&sizeOk&&m.A==1&&m.B==0&&m.C==0&&m.D==1&&size is >=4 and <=100&&FPDFPage_GetRotation(page)==0&&FPDFTextObj_GetTextRenderMode(obj)==0&&text.Length>0&&!text.Any(char.IsControl);
    result.Add(new(i,obj,text,Bounds(obj),m,size,editable));
   }
   return result;
  }finally{FPDFText_ClosePage(textPage);}
 }
 // 显式 Unicode 映射避免同一字形对应多个字符时，保存后出现乱码或错误字符。
 internal void PrepareFont(string text)
 {
  using var face=SKTypeface.FromFile(PdfFontSet.PathOf("NotoSansSC-Regular"))??throw Error("pdf_font","PDF 字体不可用。");
  var runes=text.EnumerateRunes().Distinct().ToArray();var map=new byte[(runes.Length+1)*2];var mappings=new List<string>();
  for(var i=0;i<runes.Length;i++){
   var glyph=face.GetGlyph(runes[i].Value);if(glyph==0)throw Error("pdf_missing_glyph","PDF 字体不支持替换文字中的字符。");
   map[(i+1)*2]=(byte)(glyph>>8);map[(i+1)*2+1]=(byte)glyph;
   mappings.Add($"<{i+1:X4}> <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(runes[i].ToString()))}>");
  }
  var cmap=new StringBuilder("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n/CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> def\n/CMapName /MonoFlowEditUnicode def\n/CMapType 2 def\n1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
  foreach(var batch in mappings.Chunk(100)){cmap.AppendLine($"{batch.Length} beginbfchar");foreach(var mapping in batch)cmap.AppendLine(mapping);cmap.AppendLine("endbfchar");}
  cmap.AppendLine("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend");
  var data=File.ReadAllBytes(PdfFontSet.PathOf("NotoSansSC-Regular"));font=FPDFText_LoadCidType2Font(Handle,data,(uint)data.Length,cmap.ToString(),map,(uint)map.Length);
  if(font==IntPtr.Zero)throw Error("pdf_font","无法嵌入 PDF 字体。");
 }
 internal PdfBounds Replace(PdfTextEdit edit)
 {
  var all=Objects(edit.Page);var source=all.Where(o=>edit.ObjectIds.Contains(o.Index)).OrderBy(o=>o.Index).ToArray();
  if(source.Length!=edit.ObjectIds.Length||string.Concat(source.Select(o=>o.Text))!=edit.ExpectedText)throw Error("pdf_stale_text","原文或文字块不匹配，请重新检查 PDF。");
  var sourceArea=source.Select(o=>o.Bounds).Aggregate(Union);
  if(all.Except(source).Any(o=>Intersects(sourceArea,o.Bounds)))throw Error("pdf_text_layout","所选文字块跨过了其他文字，请分别修改。");
  var first=source[0];
  if(source.Any(o=>!o.Editable||Math.Abs(o.Matrix.F-first.Matrix.F)>1||Math.Abs(o.Size-first.Size)>0.1f))throw Error("pdf_text_layout","仅支持同一行、字号一致的普通水平文字。");
  if(FPDFPageObj_GetFillColor(first.Handle,out var red,out var green,out var blue,out var alpha)==0||alpha!=255)throw Error("pdf_text_layout","暂不支持此文字样式。");
  var obj=FPDFPageObj_CreateTextObj(Handle,font,first.Size);if(obj==IntPtr.Zero)throw Error("pdf_invalid","无法创建 PDF 文字。");
  try{
   var matrix=first.Matrix;
   if(FPDFText_SetText(obj,Encoding.Unicode.GetBytes(edit.Text+"\0"))==0||FPDFPageObj_SetMatrix(obj,ref matrix)==0||FPDFPageObj_SetFillColor(obj,red,green,blue,alpha)==0)throw Error("pdf_invalid","无法写入 PDF 文字。");
   var bounds=Bounds(obj);var page=Page(edit.Page);
   if(bounds.Left<0||bounds.Right>FPDF_GetPageWidthF(page)||bounds.Bottom<0||bounds.Top>FPDF_GetPageHeightF(page))throw Error("pdf_text_overflow","替换文字超出页面，请缩短内容。");
   if(all.Except(source).Any(o=>Intersects(bounds,o.Bounds,0.5f)))throw Error("pdf_text_overflow","替换文字会覆盖相邻文字，请缩短内容。");
   for(var i=0;i<FPDFPage_CountObjects(page);i++){
    var other=FPDFPage_GetObject(page,i);if(FPDFPageObj_GetType(other)==1)continue;
    var obstacle=Bounds(other);
    if(!Intersects(sourceArea,obstacle)&&Intersects(bounds,obstacle))throw Error("pdf_text_overflow","替换文字会跨过图形或表格边界，请缩短内容。");
   }
   // 只容许实际目标文字的前后区域变化，模型不能指定大范围遮罩放宽校验。
   var area=source.Select(o=>o.Bounds).Append(bounds).Aggregate(Union);
   foreach(var old in source){if(FPDFPage_RemoveObject(page,old.Handle)==0)throw Error("pdf_invalid","无法替换 PDF 文字。");FPDFPageObj_Destroy(old.Handle);}
   if(FPDFPage_InsertObjectAtIndex(page,obj,(nuint)first.Index)==0)throw Error("pdf_invalid","无法插入 PDF 文字。");obj=IntPtr.Zero;dirty.Add(edit.Page);return area;
  }finally{if(obj!=IntPtr.Zero)FPDFPageObj_Destroy(obj);}
 }
 internal static bool Intersects(PdfBounds a,PdfBounds b,float inset=0)=>a.Left<b.Right-inset&&a.Right>b.Left+inset&&a.Bottom<b.Top-inset&&a.Top>b.Bottom+inset;
 internal static PdfBounds Union(PdfBounds a,PdfBounds b)=>new(Math.Min(a.Left,b.Left),Math.Min(a.Bottom,b.Bottom),Math.Max(a.Right,b.Right),Math.Max(a.Top,b.Top));
 internal void Generate(){foreach(var n in dirty)if(FPDFPage_GenerateContent(Page(n))==0)throw Error("pdf_invalid","PDF 页面保存失败。");dirty.Clear();}
 internal void Save(string path)
 {
  Generate();using var output=File.Create(path);Exception? error=null;
  WriteBlock writer=(_,data,size)=>{try{var length=checked((int)size.Value);if(output.Length+length>FileUploadLimits.MaximumBytes)throw Error("pdf_limit","修改后的 PDF 超过文件大小上限。");var bytes=new byte[length];Marshal.Copy(data,bytes,0,length);output.Write(bytes);return 1;}catch(Exception ex){error=ex;return 0;}};
  var callbacks=new FileWrite{Version=1,Writer=Marshal.GetFunctionPointerForDelegate(writer)};
  var ok=FPDF_SaveAsCopy(Handle,ref callbacks,new CULong(2));GC.KeepAlive(writer);
  if(error is RuleViolation rule)throw rule;if(ok==0||error is not null)throw Error("pdf_invalid","PDF 文件保存失败。");
 }
 internal SKBitmap Render(int number)
 {
  var page=Page(number);var width=(int)Math.Ceiling(FPDF_GetPageWidthF(page)*1.5);var height=(int)Math.Ceiling(FPDF_GetPageHeightF(page)*1.5);
  var image=new SKBitmap(width,height,SKColorType.Bgra8888,SKAlphaType.Premul);var bitmap=FPDFBitmap_CreateEx(width,height,4,image.GetPixels(),image.RowBytes);
  if(bitmap==IntPtr.Zero){image.Dispose();throw Error("pdf_invalid","PDF 页面渲染失败。");}
  try{FPDFBitmap_FillRect(bitmap,0,0,width,height,new CULong(0xffffffff));FPDF_RenderPageBitmap(bitmap,page,0,0,width,height,0,1);return image;}
  catch{image.Dispose();throw;}
  finally{FPDFBitmap_Destroy(bitmap);}
 }
 public void Dispose(){foreach(var page in pages.Values)FPDF_ClosePage(page);if(font!=IntPtr.Zero)FPDFFont_Close(font);FPDF_CloseDocument(Handle);}
}
