using System.Xml.Linq;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
// A package built from scratch, not an uploaded template: four parts with formatting written per run. The
// print lane's fill engine cannot be reused here because it only substitutes into a file someone uploaded.
public sealed class WordArtifactRenderer:IArtifactRenderer
{
 static readonly XNamespace W="http://schemas.openxmlformats.org/wordprocessingml/2006/main",
  C="http://schemas.openxmlformats.org/package/2006/content-types",
  P="http://schemas.openxmlformats.org/package/2006/relationships",
  R="http://schemas.openxmlformats.org/officeDocument/2006/relationships",
  WP="http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing",
  A="http://schemas.openxmlformats.org/drawingml/2006/main",
  PIC="http://schemas.openxmlformats.org/drawingml/2006/picture";
 const int PageWidth=11906,PageHeight=16838,Gutter=1120,ContentWidth=PageWidth-Gutter*2;
 public string Engine=>"artifact-docx-v1";
 public IReadOnlyList<string> Formats=>["docx"];
 public byte[] Render(string format,string layout,ArtifactSnapshot snapshot)
 {
  if(format!="docx")throw new RuleViolation("当前渲染器不支持该产物格式。");
  var content=snapshot.Content;
  content.Validate();
  ArtifactLayouts.Label(layout);
  var compact=layout=="summary";
  var body=new List<XElement>{Banner(),Paragraph(content.Title,36,true,"1C1F23",0,compact?80:200)};
  var media=new List<(string Name,byte[] Data)>();
  void Text(string value,int size,bool bold,string color,int before,int after)=>body.Add(Paragraph(value,size,bold,color,before,after));
  void Figure(ArtifactBlock block)
  {
   var image=ArtifactSvg.Render(block.Svg!);
   var name="figure"+(media.Count+1)+".png";
   media.Add((name,image.Png));
   body.Add(ImageParagraph(name,media.Count,image.Width,image.Height,block.Text));
   if(block.Text.Length>0)Text(block.Text,18,false,"697079",0,120);
  }
  void Table(XElement table)
  {
   body.Add(table);
   // Word joins two directly adjacent tables, and a body may not end on a table.
   body.Add(new XElement(W+"p"));
  }
  foreach(var block in content.Blocks)
  {
   if(block.Kind=="document")
   {
    var document=snapshot.Documents.FirstOrDefault(d=>Same(d.Data,block.Data))??throw new RuleViolation("单据数据未读取到，请重新生成。");
    Text(document.Caption,24,true,"1C1F23",compact?60:160,40);
    if(block.Text.Length>0)Text(block.Text,20,false,"5A626B",0,40);
    if(document.Fields.Count>0)Table(Grid(Fields(document),[ContentWidth*3/10,ContentWidth*7/10]));
    foreach(var table in document.Tables)Table(Grid(Rows(table),Even(table.Columns.Count)));
    continue;
   }
   if(block.Kind=="table"){Table(Grid(Rows(block.Table!),Even(block.Table!.Columns.Count)));continue;}
   if(block.Kind=="image"){Figure(block);continue;}
   if(block.Kind=="heading"){Text(block.Text,26,true,"1C1F23",compact?60:160,40);continue;}
   Text(block.Text,21,false,"1C1F23",0,compact?20:40);
  }
  Text(ArtifactNotice.Footer+"。",18,false,"697079",240,0);
  var parts=new Dictionary<string,XDocument>
  {
   ["[Content_Types].xml"]=new XDocument(new XElement(C+"Types",
    new XElement(C+"Default",new XAttribute("Extension","rels"),new XAttribute("ContentType","application/vnd.openxmlformats-package.relationships+xml")),
    new XElement(C+"Default",new XAttribute("Extension","xml"),new XAttribute("ContentType","application/xml")),
    media.Count>0?new XElement(C+"Default",new XAttribute("Extension","png"),new XAttribute("ContentType","image/png")):null,
    new XElement(C+"Override",new XAttribute("PartName","/word/document.xml"),new XAttribute("ContentType","application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml")))),
   ["_rels/.rels"]=new XDocument(new XElement(P+"Relationships",new XElement(P+"Relationship",new XAttribute("Id","rId1"),
    new XAttribute("Type",R.NamespaceName+"/officeDocument"),new XAttribute("Target","word/document.xml")))),
   ["word/document.xml"]=new XDocument(new XElement(W+"document",new XElement(W+"body",body,
    new XElement(W+"sectPr",new XElement(W+"pgSz",new XAttribute(W+"w",PageWidth),new XAttribute(W+"h",PageHeight)),
     new XElement(W+"pgMar",new XAttribute(W+"top",Gutter),new XAttribute(W+"right",Gutter),new XAttribute(W+"bottom",Gutter),
      new XAttribute(W+"left",Gutter),new XAttribute(W+"header",720),new XAttribute(W+"footer",720),new XAttribute(W+"gutter",0))))))
  };
  if(media.Count>0)parts["word/_rels/document.xml.rels"]=new XDocument(new XElement(P+"Relationships",
   media.Select((item,index)=>new XElement(P+"Relationship",new XAttribute("Id","rIdImg"+(index+1)),
    new XAttribute("Type",R.NamespaceName+"/image"),new XAttribute("Target","media/"+item.Name)))));
  var binaries=new Dictionary<string,byte[]>();
  foreach(var (name,data) in media)binaries["word/media/"+name]=data;
  var bytes=OfficePackage.Write(binaries,parts);
  if(bytes.Length is <1 or >GeneratedFileLimits.MaximumBytes)throw new RuleViolation("产物文件为空或超过大小上限。");
  return bytes;
 }
 static IReadOnlyList<int> Even(int columns)=>[..Enumerable.Range(0,columns).Select(_=>ContentWidth/columns)];
 static bool Same(ArtifactData left,ArtifactData? right)=>right is not null&&left.Kind==right.Kind&&left.Id==right.Id&&left.Revision==right.Revision;
 // Every figure comes from the resolved document; the sentence the model wrote stays a separate paragraph.
 static IReadOnlyList<IReadOnlyList<string>> Fields(ResolvedDocument document)
 {
  var rows=new List<IReadOnlyList<string>>();
  foreach(var field in document.Fields)rows.Add(new[]{field.Caption,field.Value});
  return rows;
 }
 static IReadOnlyList<IReadOnlyList<string>> Rows(ArtifactTable table)
 {
  var rows=new List<IReadOnlyList<string>>{table.Columns};
  foreach(var row in table.Rows)rows.Add(row);
  return rows;
 }
 static XElement Banner()=>new XElement(W+"p",new XElement(W+"pPr",
   new XElement(W+"shd",new XAttribute(W+"val","clear"),new XAttribute(W+"color","auto"),new XAttribute(W+"fill","FDF6E3")),
   new XElement(W+"pBdr",new XElement(W+"left",new XAttribute(W+"val","single"),new XAttribute(W+"sz","18"),new XAttribute(W+"space","4"),new XAttribute(W+"color","B7791F"))),
   new XElement(W+"spacing",new XAttribute(W+"after","160"))),
  Run(ArtifactNotice.Banner,18,true,"7A5A11"));
 // Sizes are half-points and spacing twentieths of a point; text always lands inside one w:t element.
 static XElement Paragraph(string text,int size,bool bold,string color,int before,int after)=>new XElement(W+"p",
  new XElement(W+"pPr",new XElement(W+"spacing",new XAttribute(W+"before",before),new XAttribute(W+"after",after))),
  Run(text,size,bold,color));
 // 图片按版心宽度等比缩放；docPr 与 cNvPr 的 id 必须唯一，图注同时写入替代文本。
 static XElement ImageParagraph(string file,int index,int pixelWidth,int pixelHeight,string caption)
 {
  var width=(long)ContentWidth*635;
  var height=width*pixelHeight/pixelWidth;
  var id=index+10;
  return new XElement(W+"p",
   new XElement(W+"pPr",new XElement(W+"spacing",new XAttribute(W+"before","0"),new XAttribute(W+"after","120"))),
   new XElement(W+"r",new XElement(W+"drawing",new XElement(WP+"inline",
    new XAttribute("distT","0"),new XAttribute("distB","0"),new XAttribute("distL","0"),new XAttribute("distR","0"),
    new XElement(WP+"extent",new XAttribute("cx",width),new XAttribute("cy",height)),
    new XElement(WP+"docPr",new XAttribute("id",id),new XAttribute("name","图示 "+index),new XAttribute("descr",caption)),
    new XElement(A+"graphic",new XElement(A+"graphicData",new XAttribute("uri",PIC.NamespaceName),
     new XElement(PIC+"pic",
      new XElement(PIC+"nvPicPr",
       new XElement(PIC+"cNvPr",new XAttribute("id",id),new XAttribute("name",file)),
       new XElement(PIC+"cNvPicPr")),
      new XElement(PIC+"blipFill",
       new XElement(A+"blip",new XAttribute(R+"embed","rIdImg"+index)),
       new XElement(A+"stretch",new XElement(A+"fillRect"))),
      new XElement(PIC+"spPr",
       new XElement(A+"xfrm",
        new XElement(A+"off",new XAttribute("x","0"),new XAttribute("y","0")),
        new XElement(A+"ext",new XAttribute("cx",width),new XAttribute("cy",height))),
       new XElement(A+"prstGeom",new XAttribute("prst","rect"),new XElement(A+"avLst"))))))))));
 }
 static XElement Run(string text,int size,bool bold,string color)
 {
  var run=new XElement(W+"r",new XElement(W+"rPr",
   new XElement(W+"rFonts",new XAttribute(W+"ascii","Calibri"),new XAttribute(W+"hAnsi","Calibri"),new XAttribute(W+"eastAsia","DengXian"),new XAttribute(W+"cs","Calibri")),
   bold?new XElement(W+"b"):null,new XElement(W+"sz",new XAttribute(W+"val",size)),new XElement(W+"szCs",new XAttribute(W+"val",size)),
   new XElement(W+"color",new XAttribute(W+"val",color))));
  OfficeWordText.AppendLines(run,text);
  return run;
 }
 static XElement Grid(IReadOnlyList<IReadOnlyList<string>> rows,IReadOnlyList<int> widths)
 {
  var grid=new XElement(W+"tblGrid");
  foreach(var width in widths)grid.Add(new XElement(W+"gridCol",new XAttribute(W+"w",width)));
  var table=new XElement(W+"tbl",new XElement(W+"tblPr",
   new XElement(W+"tblW",new XAttribute(W+"w",ContentWidth),new XAttribute(W+"type","dxa")),
   new XElement(W+"tblBorders",Border("top"),Border("left"),Border("bottom"),Border("right"),Border("insideH"),Border("insideV")),
   new XElement(W+"tblLayout",new XAttribute(W+"type","fixed")),
   new XElement(W+"tblCellMar",new XElement(W+"left",new XAttribute(W+"w","80"),new XAttribute(W+"type","dxa")),
    new XElement(W+"right",new XAttribute(W+"w","80"),new XAttribute(W+"type","dxa")))),grid);
  for(var index=0;index<rows.Count;index++)
  {
   var row=new XElement(W+"tr");
   for(var column=0;column<widths.Count;column++)row.Add(Cell(rows[index],column,index==0,widths[column]));
   table.Add(row);
  }
  return table;
 }
 static XElement Border(string side)=>new XElement(W+side,new XAttribute(W+"val","single"),new XAttribute(W+"sz","4"),
  new XAttribute(W+"space","0"),new XAttribute(W+"color","D5D9DE"));
 // A short row leaves the trailing cells empty instead of shifting the remaining figures sideways.
 static XElement Cell(IReadOnlyList<string> values,int column,bool header,int width)=>new XElement(W+"tc",
  new XElement(W+"tcPr",new XElement(W+"tcW",new XAttribute(W+"w",width),new XAttribute(W+"type","dxa")),
   header?new XElement(W+"shd",new XAttribute(W+"val","clear"),new XAttribute(W+"color","auto"),new XAttribute(W+"fill","F2F4F6")):null),
  Paragraph(column<values.Count?values[column]:"",20,header,header?"1C1F23":"33383E",0,0));
}
