using MonoFlow.Domain;
namespace MonoFlow.Web;

public static class ConversationQuote
{
 public static string Append(string current,string source)
 {
  var excerpt=string.Concat(source.Trim().EnumerateRunes().Take(1000));
  if(excerpt.Length<source.Trim().Length)excerpt+="…";
  var quote=string.Join("\n",excerpt.Replace("\r\n","\n").Replace('\r','\n').Split('\n').Select(line=>"> "+line));
  var combined=(current.Length>0?current+"\n\n":"")+quote+"\n\n";
  if(combined.Length>4000)throw new RuleViolation("输入框空间不足，请精简文字后再引用。");
  return combined;
 }
}
