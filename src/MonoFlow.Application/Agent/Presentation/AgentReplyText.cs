namespace MonoFlow.Application;

public static class AgentReplyText
{
 // MAF's historical tool compaction records are model context, not conversation replies.
 // Keep ordinary JSON answers intact; only the framework's explicit marker is reserved.
 const string Marker="[Tool Calls]";
 public static bool IsInternalSummary(string text)=>text.TrimStart().StartsWith(Marker,StringComparison.Ordinal);
 // Hold only an undecided prefix, so split SSE tokens cannot briefly expose an internal summary.
 public sealed class StreamFilter
 {
  string pending="";bool decided;
  readonly ConversationSuggestions.StreamFilter suggestion=new();
  public bool Internal{get;private set;}
  public bool HasSuggestionMetadata=>suggestion.HasMetadata;
  public IReadOnlyList<string> Suggestions=>suggestion.Suggestions;
  public string Append(string text)
  {
   if(Internal)return "";if(decided)return suggestion.Append(text);
   pending+=text;var start=pending.TrimStart();
   if(start.StartsWith(Marker,StringComparison.Ordinal)){Internal=true;pending="";return "";}
   if(Marker.StartsWith(start,StringComparison.Ordinal)){if(start.Length==0)pending="";return "";}
   var visible=pending;pending="";decided=true;return suggestion.Append(visible);
  }
  public string Complete(){var text=pending;pending="";decided=true;return suggestion.Append(text)+suggestion.Complete();}
 }
 public static string ForDisplay(string text)=>IsInternalSummary(text)?"":text;
}
