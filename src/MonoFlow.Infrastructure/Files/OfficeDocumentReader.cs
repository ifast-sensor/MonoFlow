using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// Content extraction is independent of template authoring rules. No formula is evaluated.
public sealed class OfficeDocumentReader
{
 static readonly XNamespace S="http://schemas.openxmlformats.org/spreadsheetml/2006/main",W="http://schemas.openxmlformats.org/wordprocessingml/2006/main",R="http://schemas.openxmlformats.org/officeDocument/2006/relationships",A="http://schemas.openxmlformats.org/drawingml/2006/main";
 readonly List<KnowledgeSection> sections=[];
 readonly List<OfficeSheetReference> sheets=[];
 readonly List<(OfficeImageReference Reference,string Part)> images=[];
 readonly List<string> warnings=[];
 int characters;
 bool unreadContent;
 public static KnowledgeExtraction Read(string name,byte[] bytes)=>WithPackage(name,bytes,package=>{
  var reader=new OfficeDocumentReader();reader.Read(package,name);
  return new KnowledgeExtraction(OfficeReadInfo.ExtractionProfile,reader.sections){Office=new(reader.sheets,reader.images.Select(i=>i.Reference).ToArray(),reader.warnings.Distinct().ToArray()){HasUnreadContent=reader.unreadContent||reader.images.Count>0}};
 });
 public static DocumentPageImage ReadImage(string name,byte[] bytes,int index)=>WithPackage(name,bytes,package=>{
  var reader=new OfficeDocumentReader();reader.Read(package,name);
  if(reader.images.Count==0)throw new RuleViolation("office_no_images");
  if(index<1||index>reader.images.Count)throw new RuleViolation("office_image_out_of_range");
  var image=reader.images[index-1];if(!image.Reference.CanRead)throw new RuleViolation("office_image_format_unsupported");
  var result=DocumentPageRenderer.Render("embedded."+image.Reference.Format,package.Bytes(image.Part),1);
  return result with{Page=index,TotalPages=reader.images.Count,Kind="embedded_image",Location=image.Reference.Location};
 });
 static T WithPackage<T>(string name,byte[] bytes,Func<OfficePackage,T> read)
 {
  try{using var package=OfficePackage.Open(name,bytes,KnowledgeService.MaximumBytes);return read(package);}
  catch(RuleViolation){throw;}
  catch(Exception ex)when(ex is InvalidDataException or IOException or XmlException or InvalidOperationException or FormatException or OverflowException or ArgumentException or IndexOutOfRangeException){throw new RuleViolation("invalid_structure");}
 }
 void Read(OfficePackage package,string name)
 {
  if(Path.GetExtension(name).Equals(".xlsx",StringComparison.OrdinalIgnoreCase))Excel(package);else Word(package);
  if(images.Count>0){warnings.Add("嵌入图片尚未读取；可按图片序号查看原图。图片序号不是工作表或打印页码。");foreach(var image in images)Add(image.Reference.Location,$"嵌入图片 {image.Reference.Index}（{image.Reference.Format}），内容尚未读取；"+(image.Reference.CanRead?"可按图片序号 "+image.Reference.Index+" 查看原图。":"此图片格式暂不支持直接理解。"));}
  if(sections.Count==0)throw new RuleViolation("empty_text");
  if(warnings.Count>0)Add("文档读取说明",string.Join("\n",warnings.Distinct()));
 }
 void Excel(OfficePackage package)
 {
  var workbook=package.Xml("xl/workbook.xml");var list=workbook.Descendants(S+"sheet").ToArray();if(list.Length>100)throw new RuleViolation("extraction_limit");
  var shared=OfficeSpreadsheet.SharedStrings(package);
  var cellFormats=OfficeSpreadsheet.NumberFormats(package);
  var date1904=(string?)workbook.Root?.Element(S+"workbookPr")?.Attribute("date1904") is "1" or "true";
  foreach(var sheet in list){
   var name=(string?)sheet.Attribute("name")??"工作表";var hidden=(string?)sheet.Attribute("state") is "hidden" or "veryHidden";
   var part=package.Resolve("xl/workbook.xml",(string?)sheet.Attribute(R+"id")??throw new RuleViolation("invalid_structure"));
   if(part is null||!part.StartsWith("xl/worksheets/"))throw new RuleViolation("invalid_structure");
   var xml=package.Xml(part);var cells=new List<(string Address,string Value,bool Hidden)>();var addresses=new HashSet<string>();var minCol=int.MaxValue;var minRow=int.MaxValue;var maxCol=0;var maxRow=0;
   foreach(var c in xml.Descendants(S+"c")){
    var address=(string?)c.Attribute("r")??"";if(!Regex.IsMatch(address,"^[A-Z]{1,3}[1-9][0-9]{0,6}$")||!addresses.Add(address))throw new RuleViolation("invalid_structure");
    var value=OfficeSpreadsheet.ReadValue(c,shared).Value;var type=(string?)c.Attribute("t");
    if(c.Element(S+"f") is{} formula){
     var formulaText=formula.Value;var sharedFormula=(string?)formula.Attribute("si");
     value=$"公式 ={(formulaText.Length>0?formulaText:"[共享公式 "+sharedFormula+"]")}；"+(value.Length>0?"缓存值="+value:"无缓存值，结果未知")+"（未重新计算）";
     warnings.Add("公式仅提供表达式和文件已有缓存值；缓存可能过期，未执行或重新计算公式。");
    }else if(string.IsNullOrWhiteSpace(value))continue;
    if(type is null or "n" && int.TryParse((string?)c.Attribute("s"),out var style)&&style>=0&&style<cellFormats.Length){
     var format=cellFormats[style];
     if(format.Length>0)value+=$"（原始数值；格式 {format}）";
    }
    var col=0;var split=0;while(split<address.Length&&char.IsAsciiLetterUpper(address[split])){col=col*26+address[split]-'A'+1;split++;}var row=int.Parse(address[split..],CultureInfo.InvariantCulture);if(col>16384||row>1048576)throw new RuleViolation("invalid_structure");minCol=Math.Min(minCol,col);maxCol=Math.Max(maxCol,col);minRow=Math.Min(minRow,row);maxRow=Math.Max(maxRow,row);
    cells.Add((address,value,(string?)c.Parent?.Attribute("hidden")=="1"));if(cells.Count>50000)throw new RuleViolation("extraction_limit");
   }
   var range=cells.Count==0?"":Column(minCol)+minRow+":"+Column(maxCol)+maxRow;sheets.Add(new(name,range,cells.Count,hidden));
   Add(name+" · 工作表",$"工作表：{name}；有效内容范围：{range}；有内容单元格：{cells.Count}；Excel 日期基准：{(date1904?1904:1900)}；"+(hidden?"隐藏工作表（已读取）。":"可见工作表。"));
   var context=$"工作表：{name}"+(hidden?"（隐藏）":"");if(context.Length>180)context=context[..180];
   var block=new StringBuilder();var first="";var last="";
   foreach(var cell in cells){
    if(block.Length>0&&block.Length+cell.Value.Length>3000){Add(name+" · "+first+"–"+last,block.ToString(),context);block.Clear();}
    if(block.Length==0)first=cell.Address;last=cell.Address;
    block.Append(cell.Address).Append(cell.Hidden?"（隐藏行）":"").Append(": ").AppendLine(cell.Value);
   }
   if(block.Length>0)Add(name+" · "+first+"–"+last,block.ToString(),context);
   var merged=xml.Descendants(S+"mergeCell").Select(x=>(string?)x.Attribute("ref")??"").ToArray();
   foreach(var batch in merged.Chunk(100))Add(name+" · 合并范围","合并单元格："+string.Join(", ",batch),context);
   if(xml.Descendants(S+"col").Any(c=>(string?)c.Attribute("hidden")=="1"))warnings.Add(name+"：包含隐藏列，内容仍已读取。");
   foreach(var drawing in xml.Descendants(S+"drawing")){
    var drawingPart=package.Resolve(part,(string?)drawing.Attribute(R+"id")??throw new RuleViolation("invalid_structure"));if(drawingPart is null){Unread(name+"：外部图形未读取。");continue;}
    foreach(var anchor in package.Xml(drawingPart).Root?.Elements()??[]){
     var from=anchor.Elements().FirstOrDefault(x=>x.Name.LocalName=="from");var position=from is null?"位置未指定":Column(int.Parse(from.Elements().Single(x=>x.Name.LocalName=="col").Value,CultureInfo.InvariantCulture)+1)+(int.Parse(from.Elements().Single(x=>x.Name.LocalName=="row").Value,CultureInfo.InvariantCulture)+1);
     AddImages(package,drawingPart,anchor,name+" · "+position);
     if(anchor.Descendants().Any(x=>x.Name.LocalName is "chart" or "sp"))Unread(name+"：图表或绘图对象未读取。");
    }
   }
   if(xml.Descendants(S+"legacyDrawing").Any())Unread(name+"：旧式图形或批注未读取。");
  }
 }
 void Word(OfficePackage package)
 {
  foreach(var entry in package.Archive.Entries.Where(e=>e.FullName is "word/document.xml" or "word/footnotes.xml" or "word/endnotes.xml" or "word/comments.xml"||e.FullName.StartsWith("word/header")&&e.FullName.EndsWith(".xml")||e.FullName.StartsWith("word/footer")&&e.FullName.EndsWith(".xml"))){
   var doc=OfficePackage.ReadXml(entry);var n=0;
   foreach(var p in doc.Descendants(W+"p")){
    var location=entry.FullName+" · 段落 "+(++n);var text=OfficeWordText.ParagraphText(p);
    if(!string.IsNullOrWhiteSpace(text))Add(location,text);
    AddImages(package,entry.FullName,p,location);
   }
   if(doc.Descendants(W+"ins").Any()||doc.Descendants(W+"del").Any())warnings.Add(entry.FullName+"：按当前正文读取修订，未纳入删除内容。");
   if(doc.Descendants(W+"instrText").Any()||doc.Descendants(W+"fldSimple").Any())warnings.Add(entry.FullName+"：只读取已保存的域显示值，未更新域。");
   if(doc.Descendants(W+"altChunk").Any()||doc.Descendants(W+"pict").Any())Unread(entry.FullName+"：存在未读取的嵌入内容或旧式图形。");
  }
 }
 void AddImages(OfficePackage package,string part,XElement element,string location)
 {
  foreach(var blip in element.Descendants(A+"blip").Where(x=>element.Name!=W+"p"||x.Ancestors(W+"p").FirstOrDefault()==element)){
   var id=(string?)blip.Attribute(R+"embed");if(id is null){Unread(location+"：外部图片未读取。");continue;}
   var imagePart=package.Resolve(part,id);if(imagePart is null){Unread(location+"：外部图片未读取。");continue;}
   var format=Path.GetExtension(imagePart).TrimStart('.').ToLowerInvariant();var index=images.Count+1;
   if(index>100)throw new RuleViolation("extraction_limit");images.Add((new(index,location+" · image "+index,format,format is "png" or "jpg" or "jpeg"),imagePart));
  }
 }
 void Unread(string warning){unreadContent=true;warnings.Add(warning);}
 void Add(string location,string text,string context="")
 {
  characters+=text.Length+context.Length;if(characters>200000||text.Contains('\0'))throw new RuleViolation("extraction_limit");
  for(var offset=0;offset<text.Length;){var length=Math.Min(3500,text.Length-offset);if(offset+length<text.Length&&char.IsHighSurrogate(text[offset+length-1]))length--;
   sections.Add(new(location+(text.Length>3500?$" · 字符 {offset+1}–{offset+length}":""),text.Substring(offset,length),context));offset+=length;if(sections.Count>2000)throw new RuleViolation("extraction_limit");}
 }
 static string Column(int n){if(n is <1 or >16384)throw new RuleViolation("invalid_structure");var result="";while(n>0){n--;result=(char)('A'+n%26)+result;n/=26;}return result;}
}
