using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MonoFlow.Domain;
using SkiaSharp;
using Svg.Skia;
using Svg.Skia.TypefaceProviders;
namespace MonoFlow.Infrastructure;
// 模型只给形状与文字，不给可执行内容：白名单重建整棵树，外部引用、脚本、滤镜和实体一律丢掉，
// 然后用随包 Noto 字体栅格化成 PNG。渲染后的像素才是产物的一部分，SVG 源码不落盘。
public static class ArtifactSvg
{
 public const int MaximumCharacters=ArtifactContent.MaximumSvgCharacters,MaximumElements=1200,MaximumDepth=12,MaximumText=400,MaximumPixels=4_000_000,MaximumPngBytes=1_000_000,DefaultWidth=1200;
 const int MaximumAttribute=4000;
 const string Namespace="http://www.w3.org/2000/svg";
 static readonly HashSet<string> Elements=new(StringComparer.Ordinal){"svg","g","rect","circle","ellipse","line","polyline","polygon","path","text","tspan","title","defs","linearGradient","radialGradient","stop"};
 static readonly HashSet<string> Attributes=new(StringComparer.Ordinal){"viewBox","preserveAspectRatio","x","y","width","height","cx","cy","r","rx","ry","x1","y1","x2","y2","points","d","transform","fill","fill-opacity","fill-rule","clip-rule","stroke","stroke-width","stroke-dasharray","stroke-linecap","stroke-linejoin","stroke-opacity","opacity","font-size","font-style","font-weight","letter-spacing","text-anchor","dominant-baseline","dx","dy","offset","stop-color","stop-opacity","gradientUnits","fx","fy","fr","spreadMethod","id"};
 static readonly HashSet<string> Gradients=new(StringComparer.Ordinal){"linearGradient","radialGradient"};
 static readonly HashSet<string> Textual=new(StringComparer.Ordinal){"text","tspan","title"};
 public static string Sanitize(string svg)
 {
  if(string.IsNullOrWhiteSpace(svg))throw new RuleViolation("图示缺少 SVG 源码。");
  if(svg.Length>MaximumCharacters)throw new RuleViolation($"图示源码不能超过 {MaximumCharacters} 个字符。");
  if(svg.Contains("<!DOCTYPE",StringComparison.OrdinalIgnoreCase)||svg.Contains("<!ENTITY",StringComparison.OrdinalIgnoreCase))throw new RuleViolation("图示不允许声明 DTD 或实体。");
  XDocument document;
  try{document=XDocument.Parse(svg,LoadOptions.None);}
  catch(XmlException){throw new RuleViolation("图示源码不是有效的 SVG。");}
  var root=document.Root??throw new RuleViolation("图示源码不是有效的 SVG。");
  if(root.Name.LocalName!="svg"||root.Name.NamespaceName is not("" or Namespace))throw new RuleViolation("图示源码的根元素必须是 svg。");
  if(root.Attribute("viewBox") is not {} box||!ViewBox(box.Value))throw new RuleViolation("图示必须用 viewBox 声明有效的画布尺寸。");
  var count=0;
  var rebuilt=Copy(root,1,ref count);
  return new XDocument(new XDeclaration("1.0","utf-8",null),rebuilt).ToString(SaveOptions.DisableFormatting);
 }
 static bool ViewBox(string value)
 {
  var parts=value.Split([' ',','],StringSplitOptions.RemoveEmptyEntries);
  if(parts.Length!=4)return false;
  var numbers=new float[4];
  for(var i=0;i<4;i++)if(!float.TryParse(parts[i],NumberStyles.Float,CultureInfo.InvariantCulture,out numbers[i]))return false;
  return numbers[2]>0&&numbers[3]>0;
 }
 static XElement Copy(XElement source,int depth,ref int count)
 {
  if(depth>MaximumDepth)throw new RuleViolation($"图示的嵌套层次不能超过 {MaximumDepth} 层。");
  if(++count>MaximumElements)throw new RuleViolation($"图示的形状不能超过 {MaximumElements} 个。");
  var rebuilt=new XElement(XName.Get(Name(source),Namespace));
  foreach(var attribute in source.Attributes())
  {
   if(attribute.IsNamespaceDeclaration)continue;
   var name=attribute.Name.LocalName;
   if(!Attributes.Contains(name))continue;
   var value=attribute.Value;
   if(value.Length>MaximumAttribute)throw new RuleViolation("图示属性值过长。");
   if(value.Contains("url(",StringComparison.OrdinalIgnoreCase)&&!LocalReference(value))continue;
   if(value.Contains("javascript:",StringComparison.OrdinalIgnoreCase)||value.Contains('<'))continue;
   if(name=="id"&&!Gradients.Contains(Name(source)))continue;
   rebuilt.SetAttributeValue(XName.Get(name),value);
  }
  foreach(var node in source.Nodes())
  {
   if(node is XText text)
   {
    if(!Textual.Contains(Name(source)))continue;
    var value=text.Value;
    if(value.Length>MaximumText)throw new RuleViolation($"图示中的单段文字不能超过 {MaximumText} 字。");
    if(value.Any(c=>char.IsControl(c)&&c is not('\n' or '\r' or '\t')))throw new RuleViolation("图示文字含有不可保存的控制字符。");
    rebuilt.Add(new XText(value));
    continue;
   }
   if(node is not XElement element||!Elements.Contains(Name(element)))continue;
   rebuilt.Add(Copy(element,depth+1,ref count));
  }
  return rebuilt;
 }
 // 只认 url(#…) 这种文档内引用；外部 URL、data: 与 http(s) 一律视为越界。
 static bool LocalReference(string value)
 {
  var start=0;
  while(true)
  {
   var index=value.IndexOf("url(",start,StringComparison.OrdinalIgnoreCase);
   if(index<0)return true;
   var open=index+4;
   var end=value.IndexOf(')',open);
   if(end<0)return false;
   var target=value[open..end].Trim().Trim('\'','"');
   if(!target.StartsWith('#'))return false;
   start=end+1;
  }
 }
 static string Name(XElement element)=>element.Name.LocalName;
 // 图示文字同样要过随包字体的缺字检查，否则 PDF 里只会留下空白。
 public static IReadOnlyList<string> Texts(string safeSvg)=>[..XDocument.Parse(safeSvg,LoadOptions.None).Descendants().Where(e=>Name(e)=="text").Select(e=>e.Value)];
 public static (byte[] Png,int Width,int Height) Render(string svg,int targetWidth=DefaultWidth)=>RenderToPng(Sanitize(svg),targetWidth);
 public static (byte[] Png,int Width,int Height) RenderToPng(string safeSvg,int targetWidth)
 {
  var svg=new SKSvg();
  var settings=svg.Settings??throw new RuleViolation("图示渲染器未就绪。");
  (settings.TypefaceProviders??=new List<ITypefaceProvider>()).Add(new PackagedTypefaceProvider());
  SKPicture picture;
  try
  {
   using var stream=new MemoryStream(Encoding.UTF8.GetBytes(safeSvg));
   picture=svg.Load(stream)??throw new RuleViolation("图示无法渲染，请检查 SVG 语法。");
  }
  catch(Exception ex)when(ex is not RuleViolation){throw new RuleViolation("图示无法渲染，请检查 SVG 语法。");}
  using(picture)
  {
   var bounds=picture.CullRect;
   if(bounds.Width<=0||bounds.Height<=0)throw new RuleViolation("图示的画布尺寸无效。");
   var width=Math.Clamp(targetWidth,120,1600);
   var scale=width/bounds.Width;
   var height=(int)Math.Ceiling(bounds.Height*scale);
   if((long)width*height>MaximumPixels)
   {
    var shrink=(float)Math.Sqrt((double)MaximumPixels/(width*height));
    width=(int)Math.Floor(width*shrink);height=(int)Math.Floor(height*shrink);scale=width/bounds.Width;
   }
   if(width<60||height<40)throw new RuleViolation("图示比例过于极端，无法成图。");
   var info=new SKImageInfo(width,height,SKColorType.Rgba8888,SKAlphaType.Premul);
   using var surface=SKSurface.Create(info)??throw new RuleViolation("图示渲染失败。");
   var canvas=surface.Canvas;
   canvas.Clear(SKColors.White);
   canvas.Scale(scale);
   canvas.Translate(-bounds.Left,-bounds.Top);
   canvas.DrawPicture(picture);
   using var image=surface.Snapshot();
   using var data=image.Encode(SKEncodedImageFormat.Png,100);
   var png=data?.ToArray()??throw new RuleViolation("图示渲染失败。");
   if(png.Length>MaximumPngBytes)throw new RuleViolation("图示生成的图片过大，请减少形状或文字。");
   return(png,width,height);
  }
 }
 // 服务器没有中文字体保证：字形一律回落到随包的 Noto Sans SC，与 PDF 文字同一份字库。
 sealed class PackagedTypefaceProvider:ITypefaceProvider
 {
  static readonly SKTypeface Regular=Bundled("NotoSansSC-Regular"),Bold=Bundled("NotoSansSC-Bold");
  static SKTypeface Bundled(string name)=>PdfFontSet.AssetsPresent()
   ?SKTypeface.FromFile(PdfFontSet.PathOf(name))??SKTypeface.Default
   :SKTypeface.Default;
  public SKTypeface? FromFamilyName(string fontFamily,SKFontStyleWeight fontWeight,SKFontStyleWidth fontWidth,SKFontStyleSlant fontStyle)
   =>fontWeight>=SKFontStyleWeight.SemiBold?Bold:Regular;
 }
}
