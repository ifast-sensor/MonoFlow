using System.Xml.Linq;
namespace MonoFlow.Infrastructure;

// 读取、模板填充、Word 产物和原件编辑共用的文字规则。
internal static class OfficeWordText
{
 internal static readonly XNamespace W="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
 internal static string ParagraphText(XElement paragraph)=>string.Concat(paragraph.Descendants()
  .Where(x=>!x.Ancestors(W+"del").Any()&&x.Ancestors(W+"p").FirstOrDefault()==paragraph)
  .Select(x=>x.Name==W+"t"?x.Value:x.Name==W+"tab"?"\t":x.Name==W+"br"?"\n":""));
 internal static void AppendLines(XElement run,string text)
 {
  var lines=text.Replace("\r","").Split('\n');
  for(var i=0;i<lines.Length;i++){if(i>0)run.Add(new XElement(W+"br"));run.Add(new XElement(W+"t",new XAttribute(XNamespace.Xml+"space","preserve"),lines[i]));}
 }
}
