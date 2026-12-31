using System.Text.RegularExpressions;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
 [Fact]public async Task Reasoning_title_and_animation_follow_actual_stage_and_preserve_the_fold()
 {
  var turn=Turn("running");var thinking=Event(turn,1,"model","模型正在思考","running");var text=Event(turn,2,"reasoning","已返回的思考内容","running");
  string Panel(string html)=>Regex.Match(html,"<details class=\"agent-thinking\"[\\s\\S]*?</details>").Value;
  var activeHtml=await Progress([turn],[thinking,text]);var active=Panel(activeHtml);Assert.Contains("正在思考…",active);Assert.Contains("operation-spinner",active);Assert.DoesNotContain(">模型</span>",active);Assert.DoesNotContain(" open",active);Assert.Single(Regex.Matches(activeHtml,"正在思考…"));Assert.DoesNotContain("class=\"agent-progress\"",activeHtml);
  var tool=Event(turn,3,"tool_started","查找客户","running");
  var paused=Panel(await Progress([turn],[thinking,text,tool]));Assert.Contains("思考过程",paused);Assert.Contains("已返回的思考内容",paused);Assert.DoesNotContain("operation-spinner",paused);
  var continued=await Progress([turn],[thinking,text,tool,Event(turn,4,"tool_completed","查找客户"),Event(turn,5,"model","模型正在思考","running"),Event(turn,6,"reasoning","继续分析","running")]);Assert.Single(Regex.Matches(continued,"正在思考…"));Assert.Contains("class=\"agent-progress\"",continued);Assert.Contains("查找客户",continued);
  var stream=Panel(await Render<AgentTurnProgress>(new(){["Turns"]=new[]{turn},["Events"]=new[]{thinking,text},["Running"]=true,["Streaming"]=true}));Assert.Contains("思考过程",stream);Assert.DoesNotContain("operation-spinner",stream);
  Assert.DoesNotContain("agent-thinking",await Progress([turn],[Event(turn,1,"model","等待模型响应","running")]));
  foreach(var state in new[]{"ready","failed","cancelled"}){
   var stopped=Turn(state);stopped.Id=turn.Id;var html=await Progress([stopped],[thinking,text]);Assert.Contains("思考过程",html);Assert.DoesNotContain("operation-spinner",html);
  }
  var waiting=await Progress([turn],[thinking,text],pending:true);Assert.Contains("等待你确认",waiting);Assert.DoesNotContain("operation-spinner",waiting);
 }
 [Fact]public async Task Old_reasoning_does_not_animate_during_a_new_request_wait()
 {
  var old=Turn("ready");var current=Turn("running");
  var html=await Progress([old,current],[Event(old,1,"reasoning","旧思考"),Event(old,2,"completed"),Event(current,1,"model","等待模型响应","running")]);
  var panel=Regex.Match(html,"<details class=\"agent-thinking\"[\\s\\S]*?</details>").Value;
  Assert.Contains("旧思考",panel);Assert.Contains("思考过程",panel);Assert.DoesNotContain("operation-spinner",panel);Assert.Contains("正在看…",html);
 }
 [Fact]public async Task Reasoning_uses_latest_snapshot_per_round_in_a_collapsed_panel()
 {
  var turn=Turn("running");var html=await Progress([turn],[Event(turn,1,"reasoning","first"),Event(turn,2,"reasoning","first and next"),Event(turn,3,"reasoning","第二轮") with{Round=2}]);
  Assert.Contains("正在思考…",html);Assert.Contains("first and next",html);Assert.Contains("第二轮",html);Assert.Single(Regex.Matches(html,"first"));Assert.DoesNotMatch("<details class=\"agent-thinking\"[^>]*open",html);
 }
 [Fact]public async Task Reasoning_snapshot_with_the_same_sequence_uses_the_latest_text()
 {
  var turn=Turn("running");var html=await Progress([turn],[Event(turn,2,"reasoning","旧快照"),Event(turn,2,"reasoning","新快照")]);
  Assert.Contains("新快照",html);Assert.DoesNotContain("旧快照",html);
 }
 [Fact]public void Stable_answer_rendering_reuses_the_cached_html()
 {
  var text=new string('甲',400);Assert.Same(AgentAnswerMarkdown.RenderStable(text),AgentAnswerMarkdown.RenderStable(text));
 }
 [Fact]public async Task Source_citation_keeps_description_from_search_and_native_step_shows_read_summary()
 {
  var turn=Turn("ready");var now=DateTime.UtcNow;
  var events=new[]{Event(turn,1,"native_tool") with{Tool="web_search",NativeId="s",Web=[new("https://example.com/","Example","searched",now){Description="实际返回的摘要"}]},Event(turn,2,"native_tool") with{Tool="web_citation",NativeId="c",Web=[new("https://example.com/","Example","cited",now)]},Event(turn,3,"native_tool") with{Tool="web_read",NativeId="read",Summary=new("网页读取摘要：{0}","读取内容概述")}};
  var html=await Render<AgentTurnSources>(new(){["Events"]=events});Assert.Contains("实际返回的摘要",html);Assert.Single(Regex.Matches(html,"href=\"https://example.com/\""));Assert.Contains("读取内容概述",await Progress([turn],events));
 }
}
