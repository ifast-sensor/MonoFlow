using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
 static AgentTurn Turn(string state,string answer="")=>new(){Id=Guid.NewGuid(),State=state,Answer=answer,CreatedAt=DateTime.UtcNow};
 static AgentProgressEvent Event(AgentTurn turn,int sequence,string kind,string text="",string status="completed")=>new(turn.Id,sequence,1,kind,"get_document",text,status){CallIndex=0};
 static async Task<string> Render<T>(Dictionary<string,object?> parameters,bool decode=true) where T:IComponent
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddTestWebAssets().AddLogging().AddSingleton(text).AddSingleton<OperationNotices>().AddSingleton<IJSRuntime>(new Js()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  return await renderer.Dispatcher.InvokeAsync(async()=>{var html=(await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters))).ToHtmlString();return decode?WebUtility.HtmlDecode(html):html;});
 }
 static Task<string> Progress(AgentTurn[] turns,AgentProgressEvent[] events,bool pending=false)=>Render<AgentTurnProgress>(new(){["Turns"]=turns,["Events"]=events,["Running"]=turns[^1].State=="running",["Failed"]=turns[^1].State=="failed",["PendingConfirmation"]=pending});
 [Fact]public async Task Blocked_confirmation_shows_the_conflict_even_when_the_model_completed_its_reply()
 {
  var turn=Turn("ready","已收到回执。");turn.ContinuationProposalId=Guid.NewGuid();
  var blocked=Event(turn,1,"tool_completed",status:"blocked") with{Tool="commit_proposal",Summary=new("提案未保存。引用资料已从版本 {0} 更新至 {1}，请重新核对提案。","5","6")};
  var html=await Progress([turn],[blocked,Event(turn,2,"completed")]);
  Assert.Contains("版本 5 更新至 6",html.Split("</summary>")[0]);
  var later=Turn("ready");
  var next=await Progress([turn,later],[blocked,Event(later,1,"completed")]);
  Assert.DoesNotContain("版本 5 更新至 6",next.Split("</summary>")[0]);
 }
 [Theory][InlineData(PricingCalculator.Inclusive,"含税单价")][InlineData(PricingCalculator.Exclusive,"含税单价")]
 public async Task Commercial_lines_show_inclusive_price_as_primary_without_changing_input_basis(string basis,string label)
 {
  var document=new SalesDocument{PriceBasis=basis,Lines=[new(){ProductName="检测仪",Unit="台",UnitPrice=100,GrossUnitPrice=113,TaxRate=13,Gross=226,Quantity=2}]};
  var html=await Render<SalesLines>(new(){["Document"]=document,["Amounts"]=true});
  Assert.Contains(label+"</th>",html);Assert.Contains("113",html);Assert.Contains("100",html);Assert.Equal(basis,document.PriceBasis);Assert.Equal(100m,document.Lines[0].UnitPrice);
  Assert.DoesNotContain("单价",await Render<SalesLines>(new(){["Document"]=document,["Amounts"]=false}));
 }
 [Theory]
 [InlineData(true,"running","· 2 分 31 秒")]
 [InlineData(false,"running","已处理 2 分 31 秒")]
 [InlineData(true,"ready","· 2 分 31 秒")]
 [InlineData(false,"ready","已处理 2 分 31 秒")]
 public async Task Initial_status_and_reply_heading_show_the_same_frozen_total(bool compact,string state,string expected)
 {
  var turn=Turn(state);turn.CreatedAt=DateTime.UtcNow.AddHours(-1);
  var events=new[]{Event(turn,1,"started") with{CreatedAt=turn.CreatedAt.AddSeconds(5)},Event(turn,2,"completed") with{CreatedAt=turn.CreatedAt.AddSeconds(151)}};
  var html=await Render<AgentProcessingDuration>(new(){["Turns"]=new[]{turn},["Events"]=events,["Compact"]=compact});
  Assert.Contains(expected,html);Assert.Single(Regex.Matches(html,"assistant-duration"));
 }
 [Fact]public async Task Initial_status_has_a_timer_before_the_first_progress_event()
 {
  var turn=Turn("running");turn.CreatedAt=DateTime.UtcNow.AddMinutes(1);
  var html=await Render<AgentProcessingDuration>(new(){["Turns"]=new[]{turn},["Compact"]=true});
  Assert.Contains("· 0 秒",html);
 }
 [Fact]public async Task Old_interrupted_reply_without_a_finish_time_does_not_show_a_misleading_duration()
 {
  Assert.DoesNotContain("assistant-duration",await Render<AgentProcessingDuration>(new(){["Turns"]=new[]{Turn("failed")}}));
 }
 [Theory]
 [InlineData("invalid_arguments","填写待修正")]
 [InlineData("product_not_found","型号未找到")]
 [InlineData("blocked","未执行")]
 [InlineData("temporarily_unavailable","暂时不可用")]
 [InlineData("needs_input","信息待补充")]
 public async Task Rejected_calls_show_the_specific_state_without_a_step_spinner(string status,string label)
 {
  var turn=Turn("running");var html=await Progress([turn],[Event(turn,1,"tool_started","读取型号","running"),Event(turn,2,"tool_completed",status:status) with{DurationMs=5500}]);
  Assert.Contains(label+" · 5.5 秒",html);Assert.DoesNotContain("处理中 ·",html);Assert.Single(Regex.Matches(html,"operation-spinner"));
 }
 [Fact]public async Task Busy_indicator_follows_current_execution_and_stops_for_completed_steps()
 {
  var previous=Turn("failed");var current=Turn("running");var started=Event(current,1,"tool_started",status:"");
  Assert.Equal(2,Regex.Matches(await Progress([previous,current],[Event(previous,1,"tool_started"),started]),"operation-spinner").Count);
  var completed=Event(current,2,"tool_completed");
  Assert.Single(Regex.Matches(await Progress([current],[started,completed]),"operation-spinner"));
  Assert.DoesNotContain("operation-spinner",await Progress([current],[started,completed,Event(current,3,"completed")]));
 }
 // Parallel calls of one tool would otherwise be identical rows, and a finished call must show
 // how long it took; an in-flight one must never inherit another call's timing.
 [Fact]public async Task Parallel_calls_number_themselves_and_report_only_their_own_duration()
 {
  var turn=Turn("running");
  var first=new AgentProgressEvent(turn.Id,1,1,"tool_started","search_products","查找产品","running"){CallIndex=7};
  var second=new AgentProgressEvent(turn.Id,2,1,"tool_started","search_products","查找产品","running"){CallIndex=8};
  var finished=new AgentProgressEvent(turn.Id,3,1,"tool_completed","search_products","查找产品","completed"){CallIndex=8,DurationMs=1940};
  var html=await Progress([turn],[first,second,finished]);
  Assert.Contains("查找产品 1/2",html);Assert.Contains("查找产品 2/2",html);
  Assert.Contains("完成 · 1.9 秒",html);Assert.DoesNotContain("处理中 ·",html);
  var serial=await Progress([turn],[first,Event(turn,2,"tool_completed") with{CallIndex=7}]);
  Assert.Contains("查找产品</span>",serial);Assert.DoesNotContain("1/1",serial);
 }
 [Fact]public async Task Completed_reads_hide_their_page_progress_row()
 {
  var turn=Turn("running");
  var started=Event(turn,1,"tool_started","读取上传文档","running") with{Tool="read_conversation_file"};
  var page=Event(turn,2,"document_progress","正在读取附件页面","running") with{Tool="read_conversation_file",Page=5,Total=5};
  var done=Event(turn,3,"tool_completed","读取上传文档") with{Tool="read_conversation_file",DurationMs=85000};
  Assert.Contains("读取附件：5/5 页",await Progress([turn],[started,page]));
  var html=await Progress([turn],[started,page,done]);
  Assert.DoesNotContain("读取附件：5/5 页",html);Assert.Contains("读取上传文档",html);
 }
 [Theory][InlineData("ready",false)][InlineData("ready",true)][InlineData("failed",false)][InlineData("cancelled",false)]
 public async Task Stopped_and_confirmation_states_never_animate(string state,bool pending)
 {
  var turn=Turn(state);Assert.DoesNotContain("operation-spinner",await Progress([turn],[Event(turn,1,"tool_started",status:"")],pending));
 }
 [Fact]public async Task Paged_history_does_not_mislabel_earlier_sources_as_unbound_references()
 {
  var view=new AgentConversationView(new(),[Turn("ready","最新答复")],[]){HasEarlier=true,Documents=[new("order",Guid.NewGuid(),"SO-EARLIER",false)],Knowledge=[new(Guid.NewGuid(),Guid.NewGuid(),"早期资料",1,"第1页","")]};
  var html=await Render<ConversationHistoricalReferences>(new(){["View"]=view});
  Assert.DoesNotContain("历史参考",html);Assert.DoesNotContain("SO-EARLIER",html);Assert.DoesNotContain("早期资料",html);
 }
 [Fact]public async Task Full_history_excludes_references_already_bound_to_a_reply()
 {
  var turn=Turn("ready");var document=new AgentDocumentReference("order",Guid.NewGuid(),"SO-BOUND",false);
  var knowledge=new KnowledgeReference(Guid.NewGuid(),Guid.NewGuid(),"有来源的资料",1,"第1页","");
  var view=new AgentConversationView(new(),[turn],[]){Documents=[document],Knowledge=[knowledge],Events=[Event(turn,1,"sources") with{Documents=[document],Knowledge=[knowledge]}]};
  var html=await Render<ConversationHistoricalReferences>(new(){["View"]=view});
  Assert.DoesNotContain("历史参考",html);Assert.DoesNotContain(document.Number,html);Assert.DoesNotContain(knowledge.Title,html);
 }
 [Fact]public async Task Truly_unbound_history_keeps_collapsed_deduplicated_links()
 {
  var document=new AgentDocumentReference("contract",Guid.NewGuid(),"CT-LEGACY",false);
  var knowledge=new KnowledgeReference(Guid.NewGuid(),Guid.NewGuid(),"历史资料",2,"第3页","");
  var view=new AgentConversationView(new(),[],[]){Documents=[document,document],Knowledge=[knowledge,knowledge]};
  var html=await Render<ConversationHistoricalReferences>(new(){["View"]=view});
  Assert.Contains("历史参考",html);Assert.DoesNotMatch("<details[^>]*\\sopen",html);
  Assert.Single(Regex.Matches(html,$"href=\"contracts/{document.Id}\""));Assert.Single(Regex.Matches(html,$"href=\"knowledge/citations/{knowledge.ChunkId}\""));
 }
 [Fact]public async Task Reply_sources_keep_both_confirmation_stages_and_default_to_collapsed()
 {
  var request=Turn("ready");var continued=Turn("ready");var document=new AgentDocumentReference("order",Guid.NewGuid(),"SO-RESULT",false);
  var events=new[]{Event(request,1,"sources") with{Documents=[document]},Event(continued,1,"sources") with{Documents=[document],Products=[new(Guid.NewGuid(),"IF-1","本轮产品",2,DateTime.UtcNow)]}};
  var html=await Render<AgentTurnSources>(new(){["Events"]=events,["Embedded"]=true});
  Assert.Single(Regex.Matches(html,$"href=\"orders/{document.Id}\""));Assert.Contains("本轮产品",html);Assert.DoesNotMatch("<details[^>]*\\sopen",html);
  var process=await Render<AgentTurnSources>(new(){["Events"]=events});Assert.Matches("<details[^>]*\\sopen",process);
  var empty=await Render<AgentTurnSources>(new(){["Events"]=Array.Empty<AgentProgressEvent>(),["Embedded"]=true});Assert.DoesNotContain("本轮参考来源",empty);
 }
 [Fact]public async Task Web_sources_separate_candidates_from_read_attempts_and_preserve_citations_on_repeated_searches()
 {
  var turn=Turn("ready");var now=DateTime.UtcNow;
  var events=new[]{Event(turn,1,"native_tool") with{Web=[new("https://example.com/cited","","cited",now),new("https://example.com/read","Read page","extracted",now)]},Event(turn,2,"native_tool") with{Web=[new("https://example.com/cited","Better title","searched",now),new("https://example.com/candidate","Candidate","searched",now)]}};
  var html=await Render<AgentTurnSources>(new(){["Events"]=events,["Embedded"]=true});
  Assert.Contains("2 个参考来源",html);Assert.Contains("1 个搜索候选",html);Assert.Contains("网页读取记录",html);Assert.Contains("回复引用",html);Assert.Contains("Better title",html);
  Assert.Single(Regex.Matches(html,"href=\"https://example.com/cited\""));
  Assert.Matches("<details class=\"web-source-group\"[^>]*open[^>]*>\\s*<summary[^>]*>回复引用",html);
  Assert.Matches("<details class=\"web-source-group\"[^>]*>\\s*<summary[^>]*>搜索候选",html);
  Assert.DoesNotMatch("<details class=\"web-source-group\"[^>]*open[^>]*>\\s*<summary[^>]*>搜索候选",html);
 }
 [Theory][InlineData("pending")][InlineData("confirmed")]
 public async Task Compact_batch_result_never_renders_confirmation_controls(string state)
 {
  var proposal=new AgentProposal{Kind="operations",Operation="batch",State=state,ConfirmationSource=state=="confirmed"?"automatic":"",ExpiresAt=DateTime.UtcNow.AddMinutes(10),PreviewJson=JsonSerializer.Serialize(new AgentOperationsPlan([]))};
  var html=await Render<AgentProposalResult>(new(){["Proposal"]=proposal});
  Assert.DoesNotContain("agent-review-controls",html);Assert.DoesNotContain("type=\"checkbox\"",html);Assert.Contains(state=="confirmed"?"自动处理":"已准备，尚未提交",html);
 }
 [Fact]public async Task Contract_body_confirmation_renders_the_revision_value()
 {
  var preview=new MonoFlow.Application.ContractOutputPreview(Guid.NewGuid(),"CT-QA-001",1,7,Guid.NewGuid(),"docx","合同模板","","");
  var proposal=new AgentProposal{Kind="contract",Operation="body_output",PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<AgentContractBodyCard>(new(){["Proposal"]=proposal});
  Assert.Contains("CT-QA-001 · R7",html);Assert.DoesNotContain("@data.Revision",html);
 }
 [Fact]public async Task Template_results_show_one_review_link_with_the_latest_state_per_template()
 {
  var turn=Turn("ready");var id=Guid.NewGuid();var first=new AgentTemplateReference(id,"contract","客户合同格式",1,1,"uploaded");
  var events=new[]{Event(turn,1,"sources") with{Templates=[first]},Event(turn,2,"sources") with{Templates=[first with{Version=3,State="needs_review"}]}};
  var html=await Render<AgentTurnTemplates>(new(){["Events"]=events});Assert.Single(Regex.Matches(html,$"href=\"/contracts/templates/{id}\""));Assert.Contains("待校对",html);Assert.DoesNotContain("待整理",html);Assert.Contains("试打后再发布",html);
 }
 [Theory][InlineData("模型已响应","正在整理答复…")][InlineData("模型正在思考","正在思考…")][InlineData("正在准备模型请求","正在整理当前情况…")][InlineData("正在读取会话上下文","正在查看已有记录…")][InlineData("正在准备工具调用","正在准备下一步…")][InlineData("正在读取网页并整理内容","正在读取网页并整理内容")]
 public async Task Live_provider_activity_renders_in_status_heading(string label,string expected)
 {var current=Turn("running");var html=await Progress([current],[Event(current,1,"model",label,"running")]);Assert.Matches("<span[^>]*role=\"status\"[^>]*>"+Regex.Escape(expected)+"</span>",html);Assert.DoesNotContain("网页读取完成",html);}
 [Fact]public async Task Continuation_has_one_progress_entry_and_uses_current_work_despite_earlier_failure()
 {
  var old=Turn("failed","前阶段已核对报价");var current=Turn("running");current.ContinuationProposalId=Guid.NewGuid();
  var html=await Progress([old,current],[Event(old,1,"budget","旧阶段中断","failed"),Event(old,2,"commentary",old.Answer),Event(old,3,"failed"),Event(current,1,"tool_started","正在核对新单据","running")]);
  Assert.Single(Regex.Matches(html,"class=\"agent-progress\""));
  Assert.Contains("正在核对新单据</span>",html);Assert.Contains("第 2 阶段",html);Assert.Contains("前阶段已核对报价",html);
  Assert.Single(Regex.Matches(html,"前阶段已核对报价"));
  Assert.DoesNotContain("这轮没完成</span>",html);
 }
 [Fact]public async Task Same_round_tool_and_call_index_in_two_stages_keep_their_own_results_and_sources()
 {
  var old=Turn("ready","早期答复");var current=Turn("ready","最终答复");current.ContinuationProposalId=Guid.NewGuid();
  var events=new[]{Event(old,1,"tool_started","旧查询"),Event(old,2,"tool_completed","旧超时","timeout"),Event(old,3,"sources") with{Products=[new(Guid.NewGuid(),"A","旧版本来源",1,DateTime.UtcNow)]},Event(old,4,"completed"),Event(current,1,"tool_started","新查询"),Event(current,2,"tool_completed"),Event(current,3,"sources") with{Products=[new(Guid.NewGuid(),"B","新版本来源",2,DateTime.UtcNow)]},Event(current,4,"completed")};
  var html=await Progress([old,current],events);
  var boundary=html.IndexOf($"data-turn-id=\"{current.Id}\"",StringComparison.Ordinal);
  var first=html[..boundary];var last=html[boundary..];
  Assert.Contains("超时</small>",first);Assert.Contains("旧版本来源",first);Assert.DoesNotContain("新版本来源",first);
  Assert.Contains("新版本来源",last);Assert.DoesNotContain("超时</small>",last);Assert.DoesNotContain("旧版本来源",last);
  Assert.Contains("早期答复",html);Assert.DoesNotContain("最终答复",html);
 }
 [Fact]public async Task Supplements_after_confirmation_do_not_steal_current_tool_progress_or_repeat_the_final_answer()
 {
  var old=Turn("ready","请确认后继续。");var current=Turn("running","当前答复");current.ContinuationProposalId=Guid.NewGuid();
  var added=Turn("ready");added.InvokeAgent=false;added.PolicyJson=JsonSerializer.Serialize(new{appendTo=current.Id});
  var html=await Render<AgentTurnProgress>(new(){["Turns"]=new[]{old,current,added},["Events"]=new[]{Event(old,1,"completed"),Event(current,1,"tool_started","读取最新资料","running")},["Running"]=true});
  Assert.Equal(2,Regex.Matches(html,"class=\"progress-stage\"").Count);Assert.Single(Regex.Matches(html,"第 1 阶段"));Assert.Single(Regex.Matches(html,"第 2 阶段"));
  Assert.Equal(2,Regex.Matches(html,"operation-spinner").Count);Assert.Contains("读取最新资料</span>",html);Assert.DoesNotContain("当前答复",html);Assert.DoesNotContain($"data-turn-id=\"{added.Id}\"",html);
 }
 [Fact]public async Task Waiting_and_completed_headings_follow_latest_stage_only()
 {
  var old=Turn("failed");var current=Turn("ready");
  var events=new[]{Event(old,1,"failed"),Event(current,1,"completed")};
  Assert.Contains("等待你确认</span>",await Progress([old,current],events,true));
  Assert.Contains("已完成</span>",await Progress([old,current],events));
 }
 [Fact]public async Task Native_and_document_progress_are_not_replaced_by_equal_ids_in_another_stage()
 {
  var old=Turn("ready");var current=Turn("running");
  var events=new[]{Event(old,1,"native_tool","旧网页结果") with{NativeId="same",Tool="web_read"},Event(old,2,"document_progress") with{Page=2,Total=2},Event(current,1,"native_tool","新网页结果","running") with{NativeId="same",Tool="web_read"},Event(current,2,"document_progress") with{Page=1,Total=3}};
  var html=await Progress([old,current],events);
  Assert.Equal(2,Regex.Matches(html,"网页读取完成|新网页结果").Count);Assert.Contains("2/2 页",html);Assert.Contains("1/3 页",html);
 }
 static AgentProposal Action(Guid id,string number)=>new(){Id=Guid.NewGuid(),Kind="order",Operation="action",State="confirmed",ResultId=id,ResultNumber=number,PreviewJson=JsonSerializer.Serialize(new AgentActionPreview("order",id,number,1,"confirm","draft","confirmed","",null,null,null,"订单生效"))};
 [Fact]public async Task Executed_cards_are_collapsed_and_result_links_remain_directly_available()
 {
  var id=Guid.NewGuid();var proposal=Action(id,"SO-1");
  var html=await Render<AgentProposalResult>(new(){["Proposal"]=proposal});
  Assert.Contains("已执行",html);Assert.DoesNotContain("<details open",html);Assert.DoesNotContain("确认执行",html);
  Assert.Contains($"href=\"/orders/{id}\"",html);Assert.True(html.IndexOf("</details>",StringComparison.Ordinal)<html.IndexOf("href=",StringComparison.Ordinal));
 }
 [Fact]public async Task Combined_result_links_deduplicate_same_object_and_keep_distinct_results()
 {
  var first=Action(Guid.NewGuid(),"SO-1");var second=Action(Guid.NewGuid(),"SO-2");
  var plan=new AgentOperationsPlan([new("a","",[],first,first.ResultId!.Value,1),new("b","",[],first,first.ResultId.Value,2),new("c","",[],second,second.ResultId!.Value,1)]);
  var proposal=new AgentProposal{Kind="operations",Operation="batch",State="confirmed",PreviewJson=JsonSerializer.Serialize(plan)};
  var html=await Render<AgentProposalResult>(new(){["Proposal"]=proposal});
  var links=html[html.LastIndexOf("</details>",StringComparison.Ordinal)..];
  Assert.Single(Regex.Matches(links,$"href=\"/orders/{first.ResultId}\""));Assert.Single(Regex.Matches(links,$"href=\"/orders/{second.ResultId}\""));
 }
 sealed class Js:IJSRuntime{public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);}
}
