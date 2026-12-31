using System.Globalization;
using System.Resources;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentProgressHeadingTests
{
 [Fact]public void Thinking_tracks_model_requests_and_stops_during_tools_and_confirmation()
 {
  List<AgentProgressEvent> events=[Event(1,"model","等待模型响应")];
  AgentProgressHeading.State State(bool pending=false)=>AgentProgressHeading.Resolve(events,true,false,false,k=>k,pending);
  Assert.Equal("模型",State().Source);Assert.False(State().Thinking);
  events.Add(Event(2,"reasoning","思考片段"));Assert.True(State().Thinking);
  events.Add(Event(3,"model","正在准备工具调用"));Assert.False(State().Thinking);
  events.Add(Event(4,"tool_started","查找客户"));Assert.Equal("工具",State().Source);Assert.False(State().Thinking);
  events.Add(Event(5,"tool_completed","查找客户"));events.Add(Event(6,"reasoning","迟到的旧快照"));Assert.False(State().Thinking);
  events.Add(Event(7,"model","正在组织回复或选择工具",2));Assert.Equal("模型",State().Source);Assert.False(State().Thinking);
  events.Add(Event(8,"reasoning","继续分析",2));Assert.True(State().Thinking);
  Assert.Equal("确认",State(true).Source);Assert.False(State(true).Processing);Assert.False(State(true).Thinking);
 }
 [Fact]public void Parallel_heading_keeps_the_remaining_action_and_native_work_stops_thinking()
 {
  List<AgentProgressEvent> events=[Event(1,"model","模型正在思考"),Event(2,"tool_started","查找客户") with{CallIndex=1},Event(3,"tool_started","读取历史原文") with{CallIndex=2},Event(4,"tool_completed","查找客户") with{CallIndex=1}];
  var state=AgentProgressHeading.Resolve(events,true,false,false,k=>k);Assert.Equal("读取历史原文",state.Title);Assert.Equal("工具",state.Source);Assert.False(state.Thinking);
  events=[Event(1,"model","模型正在思考"),Event(2,"native_tool","互联网资料") with{Tool="web_search",NativeId="web"}];
  state=AgentProgressHeading.Resolve(events,true,false,false,k=>k);Assert.Equal("工具",state.Source);Assert.False(state.Thinking);
  events.Add(events[1] with{Sequence=3,Status="completed"});events.Add(Event(4,"reasoning","分析网页"));
  Assert.True(AgentProgressHeading.Resolve(events,true,false,false,k=>k).Thinking);
 }
 static readonly ResourceManager Resources=new("MonoFlow.Web.Resources.Interface",typeof(UiText).Assembly);
 static AgentProgressEvent Event(int sequence,string kind,string text,int round=1)=>new(Guid.Empty,sequence,round,kind,"search_customers",text,kind=="tool_completed"?"completed":"running");
 [Theory]
 [InlineData("zh-CN","正在核对结果…")]
 [InlineData("en-US","Checking the result…")]
 public void Model_review_and_next_tool_have_distinct_headings(string language,string expected)
 {
  string Translate(string key)=>Resources.GetString(key,CultureInfo.GetCultureInfo(language))??key;
  List<AgentProgressEvent> events=[Event(1,"tool_started","查找客户"),Event(2,"tool_completed","查找客户完成"),Event(3,"model","正在组织回复或选择工具",2)];
  Assert.Equal(expected,AgentProgressHeading.Text(events,true,false,false,Translate));events.Add(Event(4,"tool_started","读取历史原文",2));Assert.Equal(Translate("读取历史原文"),AgentProgressHeading.Text(events,true,false,false,Translate));
 }
 [Fact]public void Actual_compaction_paging_streaming_and_terminal_states_take_precedence()
 {
  List<AgentProgressEvent> events=[Event(1,"tool_completed","查找客户完成"),Event(2,"model","正在整理较早的会话背景")];string Title(bool running=true,bool failed=false,bool streaming=false)=>AgentProgressHeading.Text(events,running,failed,streaming,k=>k);
  Assert.Equal("正在整理较早的会话背景",Title());events.Add(Event(3,"document_progress","正在读取附件页面") with{Page=2,Total=5});Assert.Equal("读取附件：2/5 页",Title());Assert.Equal("正在写答复…",Title(streaming:true));events.Add(Event(4,"completed","已完成"));Assert.Equal("已完成",Title(streaming:true));Assert.Equal("这轮没完成",Title(failed:true));
 }
 [Fact]public void Initial_model_wait_does_not_claim_a_tool_action_that_has_not_happened()
 {Assert.Equal("正在看…",AgentProgressHeading.Text([Event(1,"model","正在组织回复或选择工具")],true,false,false,k=>k));}
 [Fact]public void Group_attention_keeps_participation_wording_while_waiting_and_reveals_real_stage()
 {
  var turn=Guid.NewGuid();
  AgentProgressEvent E(int sequence,string kind,string text)=>new(turn,sequence,1,kind,"",text,"running");
  Assert.Equal("先看看要不要接话…",AgentProgressHeading.GroupAttention([],k=>k,turn));
  Assert.Equal("先看看要不要接话…",AgentProgressHeading.GroupAttention([E(1,"participation","先看看要不要接话…"),E(2,"model","等待模型响应")],k=>k,turn));
  Assert.Equal("正在思考…",AgentProgressHeading.GroupAttention([E(1,"model","模型正在思考")],k=>k,turn));
  Assert.Equal("正在准备下一步…",AgentProgressHeading.GroupAttention([E(1,"model","正在准备工具调用")],k=>k,turn));
  Assert.Equal("正在梳理前文…",AgentProgressHeading.GroupAttention([E(1,"compacting","正在整理较早上下文")],k=>k,turn));
  Assert.Equal("正在看…",AgentProgressHeading.Text([E(1,"model","等待模型响应")],true,false,false,k=>k));
 }
 [Theory]
 [InlineData("zh-CN","查找客户 等 3 项进行中")]
 [InlineData("en-US","Finding customers · 3 running in parallel")]
 // One model decision opens several calls; naming only the last publisher reads like serial work.
 public void Open_calls_are_counted_instead_of_hopping_between_actions(string language,string expected)
 {
  string Translate(string key)=>Resources.GetString(key,CultureInfo.GetCultureInfo(language))??key;
  var events=new[]{Event(1,"tool_started","查找客户"),Event(2,"tool_started","读取历史原文") with{CallIndex=2},Event(3,"tool_started","查找客户") with{CallIndex=3,Tool="get_customer"}};
  Assert.Equal(expected,AgentProgressHeading.Text(events,true,false,false,Translate));
  // A single call in flight keeps the plain action label, so serial turns are unchanged.
  Assert.Equal(Translate("查找客户"),AgentProgressHeading.Text([events[0]],true,false,false,Translate));
 }
 [Theory][InlineData("模型已响应","正在整理答复…")][InlineData("模型正在思考","正在思考…")][InlineData("正在准备模型请求","正在整理当前情况…")][InlineData("正在读取会话上下文","正在查看已有记录…")][InlineData("正在准备工具调用","正在准备下一步…")][InlineData("正在读取网页并整理内容","正在读取网页并整理内容")]
 public void Provider_activity_is_visible_without_claiming_completion(string label,string expected)=>Assert.Equal(expected,AgentProgressHeading.Text([Event(1,"model",label)],true,false,false,k=>k));
 [Theory]
 [InlineData("zh-CN","正在准备模型请求","正在整理当前情况…")]
 [InlineData("en-US","正在准备模型请求","Preparing the current context…")]
 [InlineData("zh-CN","正在读取会话上下文","正在查看已有记录…")]
 [InlineData("en-US","正在读取会话上下文","Reviewing existing records…")]
 public void Internal_model_setup_phrases_use_user_facing_headings(string language,string label,string expected)
 {
  string Translate(string key)=>Resources.GetString(key,CultureInfo.GetCultureInfo(language))??key;
  Assert.Equal(expected,AgentProgressHeading.Text([Event(1,"model",label)],true,false,false,Translate));
 }
 [Theory]
 [InlineData("zh-CN","已完成","等待你确认")]
 [InlineData("en-US","Completed","Awaiting your confirmation")]
 public void Terminal_heading_uses_live_confirmation_card_state(string language,string finished,string waiting)
 {
  string Translate(string key)=>Resources.GetString(key,CultureInfo.GetCultureInfo(language))??key;
  var events=new[]{Event(1,"proposal","提案已生成"),Event(2,"completed","已完成")};
  Assert.Equal(waiting,AgentProgressHeading.Text(events,false,false,false,Translate,true));
  Assert.Equal(finished,AgentProgressHeading.Text(events,false,false,false,Translate,false));
  Assert.Equal(Translate("这轮没完成"),AgentProgressHeading.Text(events,false,true,false,Translate,true));
 }
}
