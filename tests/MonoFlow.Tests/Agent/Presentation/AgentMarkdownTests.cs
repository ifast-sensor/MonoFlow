using Markdig;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
public class AgentMarkdownTests
{
 [Theory]
 [InlineData("\n")]
 [InlineData("\r\n")]
 public void Table_immediately_after_list_item_is_rendered_without_losing_values(string newline)
 {
  var markdown=string.Join(newline,new[]{"**合同摘要**","- 客户：示例公司","- 附件明细：","| # | 名称 | 型号 | 数量 | 单位 | 单价 | 小计 |","|---|---|---|---|---|---|---|","| 1 | 主机 | P1 | 1 | 台 | 60,000 | 60,000 |","| 2 | 软件 | 标准版 | 1 | 套 | 10,000 | 10,000 |","| | | | | | **合计** | **70,000** |","","**待确认**","1. 价格口径"});
  var html=AgentAnswerMarkdown.Render(markdown);
  Assert.Contains("<table>",html);
  Assert.Contains("<td>60,000</td>",html);
  Assert.Contains("<strong>70,000</strong>",html);
  Assert.Contains("<strong>待确认</strong>",html);
  Assert.Equal(7,System.Text.RegularExpressions.Regex.Matches(html,"<th>").Count);
  Assert.Equal(4,System.Text.RegularExpressions.Regex.Matches(html,"<tr>").Count);
 }
 [Fact]
 public void Answers_format_tables_and_business_links_without_raw_html_or_external_resources()
 {
  var html=AgentAnswerMarkdown.Render("## 标题\n\n**重点**\n\n|型号|数量|\n|---|---|\n|P1|2|\n\n[发货](/shipments) [外链](https://example.com) [脚本](javascript:alert(1)) ![图片](https://example.com/a.png)\n\n<script>alert(1)</script><img src=x onerror=alert(1)>");
  Assert.Contains("<h2>",html);Assert.Contains("<strong>",html);Assert.Contains("<table>",html);Assert.Contains("href=\"/shipments\"",html);Assert.DoesNotContain("href=\"http",html);Assert.DoesNotContain("href=\"javascript",html);Assert.DoesNotContain("<script",html);Assert.DoesNotContain("<img",html);
 }
 [Theory]
 [InlineData("附件明细：\n")]
 [InlineData("- 附件明细：\n")]
 [InlineData("1. 附件明细：\n")]
 [InlineData("- 附件明细：\n\n")]
 public void Valid_table_boundaries_preserve_alignment_and_escaped_pipes(string prefix)
 {
  var html=AgentAnswerMarkdown.Render(prefix+"| 名称 | 金额 |\n| :--- | ---: |\n| A\\|B | **100** |");
  Assert.Contains("<table>",html);
  Assert.Contains("A|B",html);
  Assert.Contains("text-align: right",html);
  Assert.Contains("<strong>100</strong>",html);
 }
 [Theory]
 [InlineData("```markdown\n- 明细：\n| 名称 | 数量 |\n| --- | --- |\n| A | 1 |\n```")]
 [InlineData("~~~\n- 明细：\n| 名称 | 数量 |\n| --- | --- |\n| A | 1 |\n~~~")]
 [InlineData("    明细：\n    | 名称 | 数量 |\n    | --- | --- |\n    | A | 1 |")]
 [InlineData("`示例\n| 名称 | 数量 |\n| --- | --- |\n| A | 1 |`")]
 [InlineData("- 明细：\n| 名称 | 数量 |\n| --")]
 [InlineData("- 明细：\n| 名称 | 数量 |\n| 普通 | 文字 |")]
 public void Literal_code_and_incomplete_or_invalid_tables_are_unchanged(string markdown)
 {
  var pipeline=new Markdig.MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();
  Assert.Equal(Markdig.Markdown.ToHtml(markdown,pipeline),AgentAnswerMarkdown.Render(markdown));
 }
 [Fact]
 public void Nested_tables_and_multiple_repaired_tables_keep_their_structure()
 {
  var nested="- 附件：\n\n  | 名称 | 数量 |\n  | --- | --- |\n  | A | 1 |\n\n- 备注";
  var pipeline=new Markdig.MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();
  Assert.Equal(Markdig.Markdown.ToHtml(nested,pipeline),AgentAnswerMarkdown.Render(nested));
  var table="- 附件：\n| 名称 | 数量 |\n| --- | --- |\n| A | 1 |";
  Assert.Equal(2,System.Text.RegularExpressions.Regex.Matches(AgentAnswerMarkdown.Render(table+"\n\n"+table),"<table>").Count);
 }
 [Theory]
 [InlineData("//example.com")][InlineData("/orders/../../logout")][InlineData("/orders/%2f%2fevil")][InlineData("/login")][InlineData("/orders?next=https://evil")]
 public void Unexpected_routes_are_plain_labels(string url)=>Assert.DoesNotContain("<a ",AgentAnswerMarkdown.Render($"[内容]({url})"));
}
