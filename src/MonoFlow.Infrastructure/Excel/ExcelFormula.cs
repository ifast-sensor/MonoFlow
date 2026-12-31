using System.Text.RegularExpressions;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// 只接受普通本地引用与常用函数；不执行公式，也不允许外部工作簿、命名公式或扩展函数。
internal sealed class ExcelFormula
{
 public const string Functions="SUM AVERAGE MIN MAX COUNT COUNTA COUNTBLANK IF IFERROR AND OR NOT ROUND ROUNDUP ROUNDDOWN ABS INT MOD SUMIF SUMIFS COUNTIF COUNTIFS AVERAGEIF AVERAGEIFS VLOOKUP HLOOKUP INDEX MATCH LEFT RIGHT MID LEN TRIM UPPER LOWER CONCATENATE TEXT VALUE DATE YEAR MONTH DAY";
 static readonly HashSet<string> Allowed=Functions.Split(' ').ToHashSet(StringComparer.OrdinalIgnoreCase);
 static readonly Regex Lex=new("""\G\s*(?:(?<reference>(?:(?:'(?:[^']|'')+'|[\p{L}_][\p{L}\p{Nd}_]*)!)?\$?[A-Za-z]{1,3}\$?[1-9][0-9]{0,6}(?::\$?[A-Za-z]{1,3}\$?[1-9][0-9]{0,6})?)(?![\p{L}\p{Nd}_])|(?<number>(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[Ee][+-]?[0-9]+)?)|(?<text>"(?:[^"]|"")*")|(?<name>[A-Za-z_][A-Za-z_0-9]*)|(?<symbol><>|<=|>=|[()+\-*/^&%=<>,]))""",RegexOptions.CultureInvariant);
 readonly List<(string Kind,string Value)> tokens=[];int offset;
 public static string Validate(string value,IEnumerable<string> sheets)
 {
  var text=value.Trim();if(text.StartsWith('='))text=text[1..];if(text.Length is <1 or >2000)throw Invalid();
  var parser=new ExcelFormula();var names=sheets.ToHashSet(StringComparer.OrdinalIgnoreCase);var position=0;
  while(position<text.Length){
   var match=Lex.Match(text,position);if(!match.Success)throw Invalid();position+=match.Length;
   var kind=new[]{"reference","number","text","name","symbol"}.Single(k=>match.Groups[k].Success);var part=match.Groups[kind].Value;
   if(kind=="reference"){
    var mark=part.LastIndexOf('!');if(mark>=0){var sheet=part[..mark];if(sheet.StartsWith('\''))sheet=sheet[1..^1].Replace("''","'");if(!names.Contains(sheet))throw new RuleViolation("公式引用的工作表不存在。","excel_formula");part=part[(mark+1)..];}
    OfficeSpreadsheet.Range(part.ToUpperInvariant());
   }
   parser.tokens.Add((kind,match.Groups[kind].Value));if(parser.tokens.Count>400)throw Invalid();
  }
  parser.Expression(0);if(parser.offset!=parser.tokens.Count)throw Invalid();return text;
 }
 void Expression(int depth)
 {
  if(depth>32)throw Invalid();Term(depth);
  while(Peek() is "+" or "-" or "&" or "=" or "<>" or "<=" or ">=" or "<" or ">"){offset++;Term(depth);}
 }
 void Term(int depth){Primary(depth);while(Peek() is "*" or "/" or "^"){offset++;Primary(depth);}}
 void Primary(int depth)
 {
  if(depth>32||offset>=tokens.Count)throw Invalid();if(Peek() is "+" or "-"){offset++;Primary(depth+1);return;}
  var item=tokens[offset++];
  if(item.Value=="("){Expression(depth+1);Require(")");}
  else if(item.Kind=="name"){
   if(item.Value.Equals("TRUE",StringComparison.OrdinalIgnoreCase)||item.Value.Equals("FALSE",StringComparison.OrdinalIgnoreCase)){}
   else{if(!Allowed.Contains(item.Value))throw Invalid();Require("(");Expression(depth+1);while(Peek()==","){offset++;Expression(depth+1);}Require(")");}
  }else if(item.Kind is not("number" or "text" or "reference"))throw Invalid();
  if(Peek()=="%")offset++;
 }
 string Peek()=>offset<tokens.Count?tokens[offset].Value:"";
 void Require(string value){if(Peek()!=value)throw Invalid();offset++;}
 static RuleViolation Invalid()=>new("公式语法或功能暂不支持。请使用普通单元格引用、运算符和常用函数；不支持外部引用、命名公式、数组或扩展函数。","excel_formula");
}
