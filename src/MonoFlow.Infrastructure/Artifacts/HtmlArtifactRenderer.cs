using System.Net;
using System.Text;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
// The model authors content, never markup: every string is encoded here, so an artifact can carry no script.
// Business figures arrive already resolved, and the banner above the title is what keeps an artifact from
// being mistaken for a document the print lane produced from a published template.
public sealed class HtmlArtifactRenderer:IArtifactRenderer
{
 public string Engine=>"artifact-html-v1";
 public IReadOnlyList<string> Formats=>["html"];
 static readonly IReadOnlyDictionary<string,string> LayoutClass=new Dictionary<string,string>{["report"]="report",["checklist"]="checklist",["summary"]="summary"};
 public byte[] Render(string format,string layout,ArtifactSnapshot snapshot)
 {
  if(format!="html")throw new RuleViolation("当前构建只能生成网页产物，其他格式尚未开放。");
  var content=snapshot.Content;
  content.Validate();
  if(!LayoutClass.TryGetValue(layout,out var css))throw new RuleViolation("不支持的产物版式。");
  var body=new StringBuilder();
  body.Append("<div class=\"banner\">").Append(Text(ArtifactNotice.Banner)).Append("</div>");
  body.Append("<h1>").Append(Text(content.Title)).Append("</h1>");
  foreach(var block in content.Blocks)
  {
   if(block.Kind=="document")
   {
    var document=snapshot.Documents.FirstOrDefault(d=>Same(d.Data,block.Data))??throw new RuleViolation("单据数据未读取到，请重新生成。");
    body.Append(Document(document,block.Text));
    continue;
   }
   if(block.Kind=="table"){body.Append(Table(block.Table!));continue;}
   if(block.Kind=="image"){body.Append(Figure(block));continue;}
   body.Append(block.Kind=="heading"?"<h2>":"<p>").Append(Text(block.Text)).Append(block.Kind=="heading"?"</h2>":"</p>");
  }
  body.Append("<p class=\"note\">").Append(Text(ArtifactNotice.Footer)).Append("。</p>");
  var html=$"""
   <!DOCTYPE html><html lang="zh-CN"><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src data:">
   <title>{Text(content.Title)}</title><style>{Style}</style></head><body class="{css}">{body}</body></html>
   """;
  var bytes=Encoding.UTF8.GetBytes(html);
  if(bytes.Length is <1 or >GeneratedFileLimits.MaximumBytes)throw new RuleViolation("产物文件为空或超过大小上限。");
  return bytes;
 }
 static bool Same(ArtifactData left,ArtifactData? right)=>right is not null&&left.Kind==right.Kind&&left.Id==right.Id&&left.Revision==right.Revision;
 static string Figure(ArtifactBlock block)
 {
  var image=ArtifactSvg.Render(block.Svg!);
  var caption=block.Text.Length>0?"<figcaption>"+Text(block.Text)+"</figcaption>":"";
  return "<figure><img src=\"data:image/png;base64,"+Convert.ToBase64String(image.Png)+"\" alt=\""+Text(block.Text.Length>0?block.Text:"图示")+"\" width=\""+image.Width+"\" height=\""+image.Height+"\"/>"+caption+"</figure>";
 }
 static string Document(ResolvedDocument document,string caption)
 {
  var html=new StringBuilder();
  html.Append("<h2>").Append(Text(document.Caption)).Append("</h2>");
  if(caption.Length>0)html.Append("<p class=\"caption\">").Append(Text(caption)).Append("</p>");
  if(document.Fields.Count>0)
  {
   html.Append("<table class=\"fields\"><tbody>");
   foreach(var field in document.Fields)html.Append("<tr><th>").Append(Text(field.Caption)).Append("</th><td>").Append(Text(field.Value)).Append("</td></tr>");
   html.Append("</tbody></table>");
  }
  foreach(var table in document.Tables)html.Append(Table(table));
  return html.ToString();
 }
 static string Text(string value)=>WebUtility.HtmlEncode(value).Replace("\r\n","\n").Replace("\n","<br/>");
 static string Table(ArtifactTable table)
 {
  var html=new StringBuilder("<table><thead><tr>");
  foreach(var column in table.Columns)html.Append("<th>").Append(Text(column)).Append("</th>");
  html.Append("</tr></thead><tbody>");
  foreach(var row in table.Rows){html.Append("<tr>");foreach(var cell in row)html.Append("<td>").Append(Text(cell)).Append("</td>");html.Append("</tr>");}
  return html.Append("</tbody></table>").ToString();
 }
 const string Style="""
  :root{color-scheme:light}body{margin:32px auto;max-width:980px;padding:0 24px;font:14px/1.7 ui-sans-serif,system-ui,"PingFang SC","Microsoft YaHei",sans-serif;color:#1c1f23}
  .banner{margin:0 0 18px;padding:8px 12px;border-left:4px solid #b7791f;background:#fdf6e3;color:#7a5a11;font-size:12px}
  h1{font-size:22px;margin:0 0 18px}h2{font-size:16px;margin:26px 0 8px}p{margin:0 0 12px;white-space:normal;overflow-wrap:anywhere}
  .caption{color:#5a626b;font-size:13px}
  table{border-collapse:collapse;width:100%;margin:8px 0 18px}th,td{border:1px solid #d5d9de;padding:7px 9px;text-align:left;vertical-align:top}thead th{background:#f2f4f6;font-weight:600}
  figure{margin:14px 0}figure img{display:block;max-width:100%;height:auto;border:1px solid #d5d9de;border-radius:4px}figcaption{margin-top:6px;color:#5a626b;font-size:13px}
  table.fields{width:auto}table.fields th{width:14em;background:#f7f8fa;font-weight:500;text-align:left}
  .note{margin-top:24px;padding-top:10px;border-top:1px solid #e2e5e9;color:#697079;font-size:12px}
  body.checklist h2::before{content:"\25A1 "}body.summary p{margin-bottom:6px}body.summary table{font-size:13px}
  @media print{body{margin:0;max-width:none}.banner{border:1px solid #b7791f;background:#fff}}
  """;
}
