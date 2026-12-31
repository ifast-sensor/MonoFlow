using System.Xml.Linq;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
// One grid, so sections become rows in reading order: a heading owns a row, a table a bordered block. Text is
// written inline rather than as a shared-string part, and a figure becomes a numeric cell only when it
// round-trips exactly, so a code like 007 stays the string the server read.
public sealed class ExcelArtifactRenderer:IArtifactRenderer
{
 static readonly XNamespace S="http://schemas.openxmlformats.org/spreadsheetml/2006/main",
  C="http://schemas.openxmlformats.org/package/2006/content-types",
  P="http://schemas.openxmlformats.org/package/2006/relationships",
  R="http://schemas.openxmlformats.org/officeDocument/2006/relationships",
  D="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing",
  A="http://schemas.openxmlformats.org/drawingml/2006/main";
 const int Body=0,Bold=1,Title=2,Banner=3,Head=4,Grid=5,Faint=6;
 // 图示在 xlsx 里按锚点行固定，像素尺寸决定打印大小；720px 约合 A4 版心宽度。
 const int FigureWidth=720,RowPixels=21;
 // A server-read figure keeps its own scale: two decimals get the money format, anything else stays general,
 // and a zero-padded code is text. Summable cells matter in xlsx, silently changing their display does not.
 const int Money=7;
 public string Engine=>"artifact-xlsx-v1";
 public IReadOnlyList<string> Formats=>["xlsx"];
 sealed record Line(int Style,IReadOnlyList<string> Values);
 public byte[] Render(string format,string layout,ArtifactSnapshot snapshot)
 {
  if(format!="xlsx")throw new RuleViolation("当前渲染器不支持该产物格式。");
  var content=snapshot.Content;
  content.Validate();
  ArtifactLayouts.Label(layout);
  var lines=new List<Line>{new(Banner,[ArtifactNotice.Banner]),new(Title,[content.Title])};
  var figures=new List<(int Row,byte[] Png,int Width,int Height,string Caption)>();
  var widest=1;
  void Add(int style,IReadOnlyList<string> values)
  {
   lines.Add(new Line(style,values));
   widest=Math.Max(widest,values.Count);
  }
  void Table(ArtifactTable table)
  {
   Add(Head,table.Columns);
   foreach(var row in table.Rows)Add(Grid,row);
  }
  foreach(var block in content.Blocks)
  {
   if(block.Kind=="document")
   {
    var document=snapshot.Documents.FirstOrDefault(d=>Same(d.Data,block.Data))??throw new RuleViolation("单据数据未读取到，请重新生成。");
    Add(Bold,[document.Caption]);
    if(block.Text.Length>0)Add(Faint,[block.Text]);
    foreach(var field in document.Fields)Add(Grid,[field.Caption,field.Value]);
    foreach(var table in document.Tables)Table(table);
    continue;
   }
   if(block.Kind=="table"){Table(block.Table!);continue;}
   if(block.Kind=="image")
   {
    var image=ArtifactSvg.Render(block.Svg!,FigureWidth);
    if(block.Text.Length>0)Add(Faint,[block.Text]);
    figures.Add((lines.Count,image.Png,image.Width,image.Height,block.Text));
    for(var rows=(int)Math.Ceiling(image.Height/(float)RowPixels);rows>0;rows--)Add(Body,[""]);
    continue;
   }
   if(block.Kind=="heading"){Add(Bold,[block.Text]);continue;}
   Add(Body,[block.Text]);
  }
  Add(Faint,[ArtifactNotice.Footer+"。"]);
  var sheet=new XElement(S+"worksheet",
   figures.Count>0?new XAttribute(XNamespace.Xmlns+"r",R.NamespaceName):null,
   new XElement(S+"dimension",new XAttribute("ref","A1:"+Address(widest-1,lines.Count))),
   new XElement(S+"sheetViews",new XElement(S+"sheetView",new XAttribute("workbookViewId","0"))),
   new XElement(S+"sheetFormatPr",new XAttribute("defaultRowHeight","16")));
  var columns=new XElement(S+"cols");
  for(var i=0;i<widest;i++)columns.Add(new XElement(S+"col",new XAttribute("min",i+1),new XAttribute("max",i+1),
   new XAttribute("width",Width(lines,i)),new XAttribute("customWidth","1")));
  sheet.Add(columns);
  var data=new XElement(S+"sheetData");
  for(var index=0;index<lines.Count;index++)
  {
   var row=new XElement(S+"row",new XAttribute("r",index+1));
   var values=lines[index].Values;
   for(var column=0;column<values.Count;column++)row.Add(CellAt(Address(column,index+1),lines[index].Style,values[column]));
   data.Add(row);
  }
  sheet.Add(data,new XElement(S+"pageMargins",new XAttribute("left","0.6"),new XAttribute("right","0.6"),
   new XAttribute("top","0.7"),new XAttribute("bottom","0.7"),new XAttribute("header","0.3"),new XAttribute("footer","0.3")));
  if(figures.Count>0)sheet.Add(new XElement(S+"drawing",new XAttribute(R+"id","rId1")));
  var parts=new Dictionary<string,XDocument>
  {
   ["[Content_Types].xml"]=new XDocument(new XElement(C+"Types",
    new XElement(C+"Default",new XAttribute("Extension","rels"),new XAttribute("ContentType","application/vnd.openxmlformats-package.relationships+xml")),
    new XElement(C+"Default",new XAttribute("Extension","xml"),new XAttribute("ContentType","application/xml")),
    new XElement(C+"Override",new XAttribute("PartName","/xl/workbook.xml"),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
    new XElement(C+"Override",new XAttribute("PartName","/xl/worksheets/sheet1.xml"),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")),
    new XElement(C+"Override",new XAttribute("PartName","/xl/styles.xml"),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml")),
    figures.Count>0?new XElement(C+"Default",new XAttribute("Extension","png"),new XAttribute("ContentType","image/png")):null,
    figures.Count>0?new XElement(C+"Override",new XAttribute("PartName","/xl/drawings/drawing1.xml"),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.drawing+xml")):null)),
   ["_rels/.rels"]=new XDocument(new XElement(P+"Relationships",new XElement(P+"Relationship",new XAttribute("Id","rId1"),
    new XAttribute("Type",R.NamespaceName+"/officeDocument"),new XAttribute("Target","xl/workbook.xml")))),
   ["xl/workbook.xml"]=new XDocument(new XElement(S+"workbook",new XAttribute(XNamespace.Xmlns+"r",R.NamespaceName),
    new XElement(S+"sheets",new XElement(S+"sheet",new XAttribute("name",SheetName(content.Title)),
     new XAttribute("sheetId","1"),new XAttribute(R+"id","rId1"))))),
   ["xl/_rels/workbook.xml.rels"]=new XDocument(new XElement(P+"Relationships",
    new XElement(P+"Relationship",new XAttribute("Id","rId1"),new XAttribute("Type",R.NamespaceName+"/worksheet"),new XAttribute("Target","worksheets/sheet1.xml")),
    new XElement(P+"Relationship",new XAttribute("Id","rId2"),new XAttribute("Type",R.NamespaceName+"/styles"),new XAttribute("Target","styles.xml")))),
   ["xl/styles.xml"]=Styles(),
   ["xl/worksheets/sheet1.xml"]=new XDocument(sheet)
  };
  var binaries=new Dictionary<string,byte[]>();
  if(figures.Count>0)
  {
   parts["xl/worksheets/_rels/sheet1.xml.rels"]=new XDocument(new XElement(P+"Relationships",
    new XElement(P+"Relationship",new XAttribute("Id","rId1"),new XAttribute("Type",R.NamespaceName+"/drawing"),new XAttribute("Target","../drawings/drawing1.xml"))));
   parts["xl/drawings/drawing1.xml"]=Drawing(figures);
   parts["xl/drawings/_rels/drawing1.xml.rels"]=new XDocument(new XElement(P+"Relationships",
    figures.Select((_,index)=>new XElement(P+"Relationship",new XAttribute("Id","rId"+(index+1)),
     new XAttribute("Type",R.NamespaceName+"/image"),new XAttribute("Target","../media/figure"+(index+1)+".png")))));
   for(var index=0;index<figures.Count;index++)binaries["xl/media/figure"+(index+1)+".png"]=figures[index].Png;
  }
  var bytes=OfficePackage.Write(binaries,parts);
  if(bytes.Length is <1 or >GeneratedFileLimits.MaximumBytes)throw new RuleViolation("产物文件为空或超过大小上限。");
  return bytes;
 }
 static bool Same(ArtifactData left,ArtifactData? right)=>right is not null&&left.Kind==right.Kind&&left.Id==right.Id&&left.Revision==right.Revision;
 static XDocument Drawing(IReadOnlyList<(int Row,byte[] Png,int Width,int Height,string Caption)> figures)
 {
  var root=new XElement(D+"wsDr",new XAttribute(XNamespace.Xmlns+"a",A.NamespaceName));
  for(var index=0;index<figures.Count;index++)
  {
   var figure=figures[index];
   long cx=(long)figure.Width*9525,cy=(long)figure.Height*9525;
   root.Add(new XElement(D+"oneCellAnchor",
    new XElement(D+"from",new XElement(D+"col","0"),new XElement(D+"colOff","0"),new XElement(D+"row",figure.Row),new XElement(D+"rowOff","0")),
    new XElement(D+"ext",new XAttribute("cx",cx),new XAttribute("cy",cy)),
    new XElement(D+"pic",
     new XElement(D+"nvPicPr",new XElement(D+"cNvPr",new XAttribute("id",index+1),new XAttribute("name","figure"+(index+1)+".png"),new XAttribute("descr",figure.Caption)),new XElement(D+"cNvPicPr")),
     new XElement(D+"blipFill",new XElement(A+"blip",new XAttribute(R+"embed","rId"+(index+1))),new XElement(A+"stretch",new XElement(A+"fillRect"))),
     new XElement(D+"spPr",new XElement(A+"xfrm",
      new XElement(A+"off",new XAttribute("x","0"),new XAttribute("y","0")),
      new XElement(A+"ext",new XAttribute("cx",cx),new XAttribute("cy",cy))),
      new XElement(A+"prstGeom",new XAttribute("prst","rect"),new XElement(A+"avLst")))),
    new XElement(D+"clientData")));
  }
  return new XDocument(root);
 }
 static string SheetName(string title)
 {
  var safe=new string(title.Where(c=>c is not ('[' or ']' or '*' or '?' or '/' or '\\')).ToArray()).Trim();
  if(safe.Length==0)safe="产物";
  return safe.Length>31?safe[..31]:safe;
 }
 // Excel measures a column width in characters of the default font, and one Chinese glyph takes two of them.
 static int Width(IReadOnlyList<Line> lines,int column)
 {
  var longest=0;
  foreach(var line in lines)if(column<line.Values.Count)longest=Math.Max(longest,Display(line.Values[column]));
  return Math.Clamp(longest*2+3,9,46);
 }
 static int Display(string value)=>value.Sum(character=>character>0x2E7F?2:1);
 static string Address(int column,int row)=>OfficeSpreadsheet.Address(column+1,row);
 static XElement CellAt(string address,int style,string value)
 {
  var cell=new XElement(S+"c",new XAttribute("r",address),new XAttribute("s",style));
  if(value.Length==0)return cell;
  if(Figure(value,out var decimals)){cell.SetAttributeValue("s",decimals==2&&style==Grid?Money:style);OfficeSpreadsheet.WriteValue(cell,"number",value);return cell;}
  OfficeSpreadsheet.WriteValue(cell,"text",value);
  return cell;
 }
 static bool Figure(string value,out int decimals)
 {
  decimals=-1;
  if(value.Length is <1 or >24||!System.Text.RegularExpressions.Regex.IsMatch(value,@"^-?(0|[1-9][0-9]*)(\.[0-9]+)?$"))return false;
  var point=value.IndexOf('.',StringComparison.Ordinal);
  decimals=point<0?0:value.Length-point-1;
  return true;
 }
 static XDocument Styles()
 {
  XElement Font(int size,bool bold,string color)=>new XElement(S+"font",new XElement(S+"sz",new XAttribute("val",size)),
   bold?new XElement(S+"b"):null,new XElement(S+"color",new XAttribute("rgb","FF"+color)),new XElement(S+"name",new XAttribute("val","等线")));
  XElement Solid(string rgb)=>new XElement(S+"fill",new XAttribute("patternType","solid"),
   new XElement(S+"fgColor",new XAttribute("rgb",rgb)),new XElement(S+"bgColor",new XAttribute("indexed","64")));
  XElement Line(string side)=>new XElement(S+side,new XAttribute("style","thin"),new XElement(S+"color",new XAttribute("rgb","FFD5D9DE")));
  XElement Xf(int font,int fill,int border,int number=0)
  {
   var xf=new XElement(S+"xf",new XAttribute("numFmtId",number),new XAttribute("fontId",font),new XAttribute("fillId",fill),
    new XAttribute("borderId",border),new XAttribute("xfId","0"),new XAttribute("applyFont","1"),
    new XAttribute("applyFill",fill>1?"1":"0"),new XAttribute("applyBorder",border>0?"1":"0"),
    number>0?new XAttribute("applyNumberFormat","1"):null);
   xf.Add(new XElement(S+"alignment",new XAttribute("vertical","center")));
   return xf;
  }
  var sheet=new XElement(S+"styleSheet");
  var fonts=new XElement(S+"fonts");
  foreach(var font in new[]{Font(11,false,"1C1F23"),Font(11,true,"1C1F23"),Font(14,true,"1C1F23"),Font(10,false,"697079")})fonts.Add(font);
  var fills=new XElement(S+"fills",new XElement(S+"fill",new XAttribute("patternType","none")),
   new XElement(S+"fill",new XAttribute("patternType","gray125")),Solid("FFFDF6E3"),Solid("FFF2F4F6"));
  var borders=new XElement(S+"borders",new XElement(S+"border",new XElement(S+"left"),new XElement(S+"right"),
   new XElement(S+"top"),new XElement(S+"bottom"),new XElement(S+"diagonal")),
   new XElement(S+"border",Line("left"),Line("right"),Line("top"),Line("bottom"),new XElement(S+"diagonal")));
  var xfs=new XElement(S+"cellXfs");
  foreach(var xf in new[]{Xf(0,0,0),Xf(1,0,0),Xf(2,0,0),Xf(1,2,0),Xf(1,3,1),Xf(0,0,1),Xf(3,0,0),Xf(0,0,1,4)})xfs.Add(xf);
  sheet.Add(fonts,fills,borders,new XElement(S+"cellStyleXfs",Xf(0,0,0)),xfs,
   new XElement(S+"cellStyles",new XElement(S+"cellStyle",new XAttribute("name","常规"),new XAttribute("xfId","0"),new XAttribute("builtinId","0"))),
   new XElement(S+"dxfs"));
  return new XDocument(sheet);
 }
}
