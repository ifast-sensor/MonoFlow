using MonoFlow.Domain;
using SkiaSharp;
namespace MonoFlow.Infrastructure;
// A4 portrait, 56pt margins. Lines are measured with the same face that draws them, so a wrap decision cannot
// disagree with what lands on the page; a page break repeats the grid header instead of orphaning rows.
// Every string handed to a primitive is recorded so the caller can check the finished file against intent.
public sealed class PdfSheet:IDisposable
{
 const float Width=595f,Height=842f;
 public const float Margin=56f;
 static readonly SKColor Ink=new(0x22,0x26,0x2b),Faint=new(0x5a,0x62,0x6b),Rule=new(0xd5,0xd9,0xde),Shade=new(0xf2,0xf4,0xf6);
 readonly SKDocument document;
 readonly SKTypeface regular,bold;
 SKCanvas? canvas;
 float cursor;
 public List<string> Written {get;}=[];
 public int Overflow {get;private set;}
 public int Pages {get;private set;}
 public float Content=>Width-Margin*2;
 public PdfSheet(SKDocument document,PdfFontSet fonts)
 {
  this.document=document;
  regular=fonts.Face("NotoSansSC-Regular");bold=fonts.Face("NotoSansSC-Bold");
  Start();
 }
 void Start(){canvas=document.BeginPage(Width,Height);cursor=Margin;}
 void Reserve(float height){if(cursor+height<=Height-Margin)return;Finish();Start();}
 void Finish()
 {
  if(canvas is null)return;
  // The page total is unknown while a page is being written, so only the ordinal can be stamped, and it is
  // stamped as the page closes: a detail table that runs to page 4 must not lose its place.
  Pages++;
  using var font=new SKFont(regular,9f);
  var text="第 "+Pages.ToString(System.Globalization.CultureInfo.InvariantCulture)+" 页";
  canvas.DrawText(text,Width-Margin-font.MeasureText(text),Height-Margin+14,font,new SKPaint{Color=Faint});
  document.EndPage();canvas=null;
 }
 public void Close()=>Finish();
 public void Dispose()=>Finish();
 public void Title(string value){Record(value);using var font=new SKFont(bold,19);Lines(value,font,Content).ForEach(line=>Draw(line,font,Ink,12));cursor+=4;}
 public void Heading(string value){Record(value);using var font=new SKFont(bold,13);Lines(value,font,Content).ForEach(line=>Draw(line,font,Ink,6));cursor+=2;}
 public void Subheading(string value){Record(value);using var font=new SKFont(bold,12);Lines(value,font,Content).ForEach(line=>Draw(line,font,Ink,6));}
 public void Body(string value){Record(value);using var font=new SKFont(regular,10.5f);Lines(value,font,Content).ForEach(line=>Draw(line,font,Ink,4));}
 public void Caption(string value){Record(value);using var font=new SKFont(regular,10);Lines(value,font,Content).ForEach(line=>Draw(line,font,Faint,2));}
 public void Note(string value)
 {
  Record(value);
  using var font=new SKFont(regular,9.5f);
  var height=font.Spacing+8;
  Reserve(height+6);
  canvas!.DrawRoundRect(new SKRect(Margin,cursor,Width-Margin,cursor+height),3,3,new SKPaint{Color=new SKColor(0xfd,0xf6,0xe3)});
  canvas.DrawText(value,Margin+8,cursor+font.Metrics.XHeight+3,font,new SKPaint{Color=new SKColor(0x7a,0x5a,0x11)});
  cursor+=height+6;
 }
 public void Footer(string value)
 {
  Record(value);
  using var font=new SKFont(regular,9f);
  Reserve(font.Spacing+12);cursor+=8;
  canvas!.DrawText(value,Margin,cursor+font.Metrics.XHeight,font,new SKPaint{Color=Faint});
 }
 // 图示按内容宽度等比缩放，超过一页高度时再按高度收窄；图注走同一套分页与行高逻辑。
 public void Figure(byte[] png,string caption)
 {
  using var image=SKImage.FromEncodedData(png)??throw new RuleViolation("图示图片无法读取。");
  var width=Content;
  var height=width*image.Height/image.Width;
  var limit=Height-Margin*2;
  if(height>limit){height=limit;width=height*image.Width/image.Height;}
  Reserve(height+(caption.Length>0?18f:8f));
  var left=Margin+(Content-width)/2;
  var rect=new SKRect(left,cursor,left+width,cursor+height);
  canvas!.DrawImage(image,rect,new SKPaint{IsAntialias=true});
  canvas!.DrawRect(rect,new SKPaint{Color=Rule,StrokeWidth=.6f,IsStroke=true});
  cursor+=height+8;
  if(caption.Length>0)Caption(caption);
 }
 public void Grid(IReadOnlyList<string> columns,IReadOnlyList<IReadOnlyList<string>> rows,IReadOnlyList<int>? weights=null)
 {
  var count=columns.Count;
  if(count==0)return;
  Record(string.Join("\n",columns));
  foreach(var row in rows)Record(string.Join("\n",row));
  // Detail tables need a wide name column and a narrow index column; equal widths would wrap the name into
  // unreadable stacks, so the caller may hand relative weights for exactly the columns being drawn.
  IReadOnlyList<int>? slice=weights is null?null:[..weights.Take(count)];
  var total=slice?.Sum()??count;
  float Cell(int index)=>slice is null?Content/count:Content*slice[index]/total;
  var lefts=new float[count];var edge=Margin;
  for(var i=0;i<count;i++){lefts[i]=edge;edge+=Cell(i);}
  using var font=new SKFont(regular,9.5f);
  // Wrap once per cell: measuring and painting must not disagree, and an over-wide token is counted once.
  IReadOnlyList<List<string>> Wrapped(IReadOnlyList<string> values)=>[..Enumerable.Range(0,count).Select(i=>Lines(values[Math.Min(i,values.Count-1)],font,Cell(i)-10))];
  float RowHeight(IReadOnlyList<List<string>> wrapped)=>Math.Max(font.Spacing+8,wrapped.Max(lines=>lines.Count*(font.Spacing+2)))+2;
  void Paint(IReadOnlyList<string> values,IReadOnlyList<List<string>> wrapped,float height,bool shade)
  {
   Reserve(height);
   var top=cursor;
   if(shade)canvas!.DrawRect(new SKRect(Margin,top,Width-Margin,top+height),new SKPaint{Color=Shade});
   for(var i=0;i<count;i++)
   {
    var y=top+font.Spacing;
    foreach(var line in wrapped[i]){canvas!.DrawText(line,lefts[i]+5,y,font,new SKPaint{Color=shade?Ink:Faint});y+=font.Spacing+2;}
   }
   for(var i=0;i<count;i++)canvas!.DrawRect(new SKRect(lefts[i],top,i==count-1?Width-Margin:lefts[i+1],top+height),new SKPaint{Color=Rule,StrokeWidth=.6f,IsStroke=true});
   cursor+=height;
  }
  var head=Wrapped(columns);var headHeight=RowHeight(head);
  Paint(columns,head,headHeight,true);
  foreach(var row in rows)
  {
   var wrapped=Wrapped(row);var height=RowHeight(wrapped);
   // A row that does not fit starts a new page, and the new page carries the header again: a detail table
   // whose columns are only named on page 1 is unreadable by page 3.
   if(cursor+height>Height-Margin&&cursor>Margin){Finish();Start();Paint(columns,head,headHeight,true);}
   Paint(row,wrapped,height,false);
  }
  cursor+=6;
 }
 void Record(string value)=>Written.Add(value);
 void Draw(string line,SKFont font,SKColor color,float after)
 {
  var height=font.Spacing+after;
  Reserve(height);
  canvas!.DrawText(line,Margin,cursor+font.Metrics.XHeight,font,new SKPaint{Color=color});
  cursor+=height;
 }
 // A value carries its own line breaks: 合同付款约定 and 条款 are joined with \n by the server, so a newline
 // must become a line, not be swallowed by the wrapper.
 List<string> Lines(string value,SKFont font,float available)
 {
  var lines=new List<string>();
  foreach(var paragraph in value.Replace("\r","").Split('\n'))
  {
   var line=new System.Text.StringBuilder();float width=0;
   foreach(var token in Tokens(paragraph).SelectMany(Fit))
   {
    var measure=font.MeasureText(token);
    if(measure>available)Overflow++;
    if(width+measure>available&&line.Length>0){lines.Add(line.ToString());line.Clear();width=0;if(token==" ")continue;}
    line.Append(token);width+=measure;
   }
   lines.Add(line.ToString());
  }
  return lines;
  // Keep ordinary words together, but split an oversized code/account at text-element boundaries.
  // Measuring the same fragments we draw preserves both the text and the overflow check.
  IEnumerable<string> Fit(string token)
  {
   if(font.MeasureText(token)<=available){yield return token;yield break;}
   var elements=System.Globalization.StringInfo.GetTextElementEnumerator(token);
   while(elements.MoveNext())yield return elements.GetTextElement();
  }
 }
 // CJK may break between characters, latin and digits stay whole; tokenising is what keeps the measured wrap
 // identical to what Skia draws.
 static IEnumerable<string> Tokens(string value)
 {
  var current=new System.Text.StringBuilder();
  foreach(var character in value)
  {
   var wide=character>=0x2E80&&character<=0xFFF0||character>=0xF900&&character<=0xFAFF||character>=0x3000&&character<=0x303F;
   if(wide)
   {
    if(current.Length>0){yield return current.ToString();current.Clear();}
    yield return character.ToString();
    continue;
   }
   if(current.Length>0&&current[^1]>=0x2E80){yield return current.ToString();current.Clear();}
   current.Append(character);
  }
  if(current.Length>0)yield return current.ToString();
 }
}
