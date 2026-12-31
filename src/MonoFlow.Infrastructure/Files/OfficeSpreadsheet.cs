using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// 读取、模板填充、产物生成和局部编辑共用单元格值与坐标规则，不计算公式。
internal static class OfficeSpreadsheet
{
 public static readonly XNamespace S="http://schemas.openxmlformats.org/spreadsheetml/2006/main",R="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
 public static string[] SharedStrings(OfficePackage package)=>package.Archive.GetEntry("xl/sharedStrings.xml") is{} entry?OfficePackage.ReadXml(entry).Descendants(S+"si").Select(x=>string.Concat(x.Descendants(S+"t").Select(t=>t.Value))).ToArray():[];
 public static string[] NumberFormats(OfficePackage package)
 {
  if(package.Archive.GetEntry("xl/styles.xml") is not{} entry)return[];var styles=OfficePackage.ReadXml(entry);
  var formats=styles.Descendants(S+"numFmt").ToDictionary(x=>(int)x.Attribute("numFmtId")!,x=>(string)x.Attribute("formatCode")!);
  return styles.Root?.Element(S+"cellXfs")?.Elements(S+"xf").Select(x=>{
   var id=(int?)x.Attribute("numFmtId")??0;return formats.GetValueOrDefault(id,id switch{1=>"0",2=>"0.00",3=>"#,##0",4=>"#,##0.00",9=>"0%",10=>"0.00%",11=>"0.00E+00",14=>"mm-dd-yy",15=>"d-mmm-yy",16=>"d-mmm",17=>"mmm-yy",18=>"h:mm AM/PM",19=>"h:mm:ss AM/PM",20=>"h:mm",21=>"h:mm:ss",22=>"m/d/yy h:mm",_=>""});
  }).ToArray()??[];
 }
 public static (string Type,string Value) ReadValue(XElement? cell,string[] shared)
 {
  if(cell is null)return("blank","");var value=cell.Element(S+"v")?.Value??"";
  return (string?)cell.Attribute("t") switch{
   "s"=>int.TryParse(value,out var i)&&i>=0&&i<shared.Length?("text",shared[i]):throw new RuleViolation("共享字符串引用无效。"),
   "inlineStr"=>("text",string.Concat(cell.Descendants(S+"t").Select(t=>t.Value))),
   "str"=>("text",value),"b"=>("boolean",value=="1"?"TRUE":value=="0"?"FALSE":value),"e"=>("error",value),"d"=>("date",value),
   _=>value.Length==0?("blank",""):("number",value)
  };
 }
 public static void WriteValue(XElement cell,string type,string value)
 {
  cell.Elements().Remove();cell.Attribute("t")?.Remove();
  if(type=="blank")return;
  if(type=="text"){cell.SetAttributeValue("t","inlineStr");cell.Add(new XElement(S+"is",new XElement(S+"t",new XAttribute(XNamespace.Xml+"space","preserve"),value)));}
  else if(type=="formula")cell.Add(new XElement(S+"f",value));
  else{cell.SetAttributeValue("t",type=="boolean"?"b":"n");cell.Add(new XElement(S+"v",value));}
 }
 public static (int Col,int Row) Parse(string value)
 {
  var m=Regex.Match(value??"",@"^\$?([A-Z]{1,3})\$?([1-9][0-9]{0,6})$");if(!m.Success)throw new RuleViolation("请使用 A1 形式的单元格坐标。","excel_parameters");
  var col=m.Groups[1].Value.Aggregate(0,(n,c)=>n*26+c-'A'+1);var row=int.Parse(m.Groups[2].Value,CultureInfo.InvariantCulture);
  if(col>16384||row>1048576)throw new RuleViolation("单元格超出 Excel 范围。","excel_parameters");return(col,row);
 }
 public static string Address(int col,int row)
 {
  if(col is <1 or >16384||row is <1 or >1048576)throw new RuleViolation("单元格超出 Excel 范围。","excel_parameters");
  var text="";while(col>0){col--;text=(char)('A'+col%26)+text;col/=26;}return text+row.ToString(CultureInfo.InvariantCulture);
 }
 public static (int Left,int Top,int Right,int Bottom) Range(string value)
 {
  var parts=(value??"").Split(':');if(parts.Length is <1 or >2)throw new RuleViolation("区域须为单个矩形，如 A1:D8。","excel_parameters");
  var a=Parse(parts[0]);var b=Parse(parts[^1]);if(a.Col>b.Col||a.Row>b.Row)throw new RuleViolation("单元格区域顺序无效。","excel_parameters");return(a.Col,a.Row,b.Col,b.Row);
 }
}
