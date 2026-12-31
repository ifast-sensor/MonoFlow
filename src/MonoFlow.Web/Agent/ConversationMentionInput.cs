using MonoFlow.Domain;
namespace MonoFlow.Web;

// The composer converts an explicitly entered name to metadata; the server still uses structured mentions.
public static class ConversationMentionInput
{
 static readonly string[] Names=["小易","Xiaoyi"];
 public static int Find(string text,IReadOnlyList<ConversationMember>? members=null)
 {
  var at=Math.Max(text.LastIndexOf('@'),text.LastIndexOf('＠'));if(at<0||at>0&&!char.IsWhiteSpace(text[at-1]))return -1;
  var query=text[(at+1)..];
  return AssistantMatches(query)||(members??[]).Any(m=>Matches(m,query))?at:-1;
 }
 public static IReadOnlyList<ConversationMention> Candidates(string text,int start,IReadOnlyList<ConversationMember> members,IReadOnlyList<ConversationMention> selected)
 {
  if(start<0||start>=text.Length)return [];
  var query=text[(start+1)..];var choices=new List<ConversationMention>();
  if(AssistantMatches(query))choices.Add(ConversationMention.Xiaoyi);
  choices.AddRange(members.Where(m=>Matches(m,query)).Select(m=>ConversationMention.User(m.Id) with{Name=m.Name}));
  return choices.Where(m=>!selected.Any(s=>s.Type==m.Type&&s.Id==m.Id)).ToArray();
 }
 static bool AssistantMatches(string query)=>Names.Any(name=>name.StartsWith(query,StringComparison.OrdinalIgnoreCase));
 static bool Matches(ConversationMember member,string query)=>member.Active&&(member.Name.Contains(query,StringComparison.OrdinalIgnoreCase)||member.Login.Contains(query,StringComparison.OrdinalIgnoreCase));
 public static int CompleteLength(string text,int start)
 {
  if(start<0||start>=text.Length||text[start] is not ('@' or '＠')||start>0&&!char.IsWhiteSpace(text[start-1]))return 0;
  foreach(var name in Names){var length=name.Length+1;var end=start+length;if(end<=text.Length&&text.AsSpan(start+1,name.Length).Equals(name,StringComparison.OrdinalIgnoreCase)&&(end==text.Length||char.IsWhiteSpace(text[end])))return length;}
  return 0;
 }
}
