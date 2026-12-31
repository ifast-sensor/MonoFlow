using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax.Inlines;
using Markdig.Syntax;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
namespace MonoFlow.Web;
public static partial class AgentAnswerMarkdown
{
 static readonly MarkdownPipeline Pipeline=new MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();
 static readonly ConcurrentDictionary<string,string> Stable=new();
 [GeneratedRegex(@"^/(?:quotations|orders|contracts|shipments|customers|products|knowledge|templates|xiaoyi)(?:/[a-zA-Z0-9_-]+)*(?:\?[a-zA-Z0-9_=&-]+)?$")]
 private static partial Regex BusinessRoute();
 [GeneratedRegex(@"(?m)^ {0,3}\|[^\r\n]+\r?\n {0,3}\|[\t :|\-]+\|[\t ]*\r?$")]
 private static partial Regex TableBoundary();
 public static string Render(string text)
 {
  using var writer=new StringWriter();var renderer=new HtmlRenderer(writer);Pipeline.Setup(renderer);
  renderer.ObjectRenderers.Replace<LinkInlineRenderer>(new SafeLinkRenderer());
  renderer.Render(ParseAnswer(text));return writer.ToString();
 }
 // 历史答复和已完成交代在流式期间会被反复重绘，按原文缓存渲染结果。
 public static string RenderStable(string text)
 {
  if(text.Length<400)return Render(text);
  if(Stable.TryGetValue(text,out var html))return html;
  if(Stable.Count>=64)Stable.Clear();
  html=Render(text);Stable.TryAdd(text,html);return html;
 }
 private static MarkdownDocument ParseAnswer(string text)
 {
  var document=Markdown.Parse(text,Pipeline);
  var candidates=TableBoundary().Matches(text);
  if(candidates.Count==0)return document;
  // A table directly after a list item can be swallowed as lazy paragraph continuation.
  // Repair only parser-validated table boundaries; preserve existing tables and literal code.
  var protectedSpans=document.Descendants().Where(x=>x is CodeBlock or CodeInline or Table).Select(x=>x.Span).ToArray();
  StringBuilder? repaired=null;
  foreach(Match candidate in candidates.Reverse())
  {
   if(candidate.Index==0||protectedSpans.Any(span=>span.Start<candidate.Index+candidate.Length&&span.End>=candidate.Index))continue;
   var previousLineEnd=candidate.Index-1;
   var previousLineStart=previousLineEnd>0?text.LastIndexOf('\n',previousLineEnd-1)+1:0;
   if(text.AsSpan(previousLineStart,previousLineEnd-previousLineStart).Trim().IsEmpty)continue;
   var table=Markdown.Parse(candidate.Value,Pipeline);
   if(table.Count!=1||table[0] is not Table)continue;
   repaired??=new StringBuilder(text);
   repaired.Insert(candidate.Index,"\n");
  }
  return repaired is null?document:Markdown.Parse(repaired.ToString(),Pipeline);
 }
 sealed class SafeLinkRenderer:HtmlObjectRenderer<LinkInline>
 {
  protected override void Write(HtmlRenderer renderer,LinkInline link)
  {
   var url=link.GetDynamicUrl?.Invoke()??link.Url;
   if(!link.IsImage&&url is not null&&BusinessRoute().IsMatch(url)){renderer.Write("<a href=\"");renderer.WriteEscape(url);renderer.Write("\">");renderer.WriteChildren(link);renderer.Write("</a>");}
   else renderer.WriteChildren(link);
  }
 }
}
