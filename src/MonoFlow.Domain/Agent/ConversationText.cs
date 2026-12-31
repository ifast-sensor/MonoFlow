using System.Text.RegularExpressions;
namespace MonoFlow.Domain;

public static class ConversationText
{
 public static string Compact(string value,int length=60)=>string.Concat(Regex.Replace(value,@"\s+"," ").Trim().EnumerateRunes().Take(length));
}
