using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Pages.Agent;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
 [Theory]
 [InlineData("private","running")][InlineData("group","running")]
 [InlineData("private","ready")][InlineData("group","ready")]
 [InlineData("private","failed")][InlineData("group","failed")]
 public async Task Confirmation_chain_has_one_combined_source_panel_in_the_conversation(string kind,string state)
 {
  var user=Guid.NewGuid();var request=Turn("ready","请核对提案，确认后保存。");
  var proposal=new AgentProposal{Id=Guid.NewGuid(),TurnId=request.Id,Kind="operations",Operation="batch",State="confirmed",PreviewJson=JsonSerializer.Serialize(new AgentOperationsPlan([]))};
  var continued=Turn(state);continued.ContinuationProposalId=proposal.Id;
  if(kind=="group")request.PolicyJson=JsonSerializer.Serialize(new{groupReply="mentioned"});
  var products=Enumerable.Range(1,45).Select(i=>new AgentProductReference(Guid.NewGuid(),$"P-{i}",$"测试产品 {i}",1,DateTime.UtcNow)).ToArray();
  // Include repeated reads across stages: the reply footer must retain all sources only once.
  var events=new[]{Event(request,1,"sources") with{Products=products[..20]},Event(continued,1,"sources") with{Products=products}};
  var view=new AgentConversationView(new(){Id=Guid.NewGuid(),Kind=kind,OwnerId=user,Title="来源验证"},[request,continued],[proposal]){ViewerId=user,Events=state=="running"?events:events.Select(e=>e with{Products=[],HasDeferredSources=true}).ToArray(),Members=[new(user,"测试同事",true,0)]};
  var html=await Conversation(view);
  Assert.Single(Regex.Matches(html,"<details class=\"turn-sources"));
  if(state=="running"){
   Assert.Contains("45 个参考来源",html);Assert.DoesNotContain("20 个参考来源",html);
   foreach(var product in products)Assert.Single(Regex.Matches(html,$"href=\"products/{product.Id}\""));
   Assert.Contains(request.Answer,html);Assert.Contains("第 2 阶段",html);
  }else{
   Assert.DoesNotContain("href=\"products/",html);Assert.DoesNotContain("progress-stage-heading",html);
   Assert.Contains("处理过程",html);Assert.Contains("参考来源",html);
  }
  Assert.DoesNotMatch("<details class=\"turn-sources[^>]*\\sopen",html);
 }
 [Theory][InlineData("private","running")][InlineData("group","running")][InlineData("private","ready")][InlineData("group","ready")]
 public async Task Appended_messages_remain_user_messages_without_creating_progress_stages(string kind,string state)
 {
  var user=Guid.NewGuid();var request=Turn(state,state=="ready"?"已按补充要求整理。":"");request.Input="请帮我整理资料";request.AuthorId=user;
  if(kind=="group")request.PolicyJson=JsonSerializer.Serialize(new{groupReply="mentioned"});
  var added=Turn("ready");added.InvokeAgent=false;added.AuthorId=user;added.Input="先只整理第一部分";added.CreatedAt=request.CreatedAt.AddSeconds(10);added.PolicyJson=JsonSerializer.Serialize(new{appendTo=request.Id,inputReceived=state=="ready"});
  var view=new AgentConversationView(new(){Id=Guid.NewGuid(),Kind=kind,OwnerId=user},[request,added],[]){ViewerId=user,Events=[Event(request,1,"model","正在准备工具调用","running")],Members=[new(user,"测试同事",true,0)]};
  var html=await Conversation(view);
  Assert.Contains(added.Input,html);Assert.Contains("title=\"已发送\"",html);Assert.Contains(state=="ready"?"本轮补充":"等待本轮接收",html);
  Assert.Equal(state=="running"?1:0,Regex.Matches(html,"class=\"progress-stage\"").Count);Assert.DoesNotContain("第 1 阶段",html);Assert.DoesNotContain("阶段答复",html);
  Assert.DoesNotContain($"data-turn-id=\"{added.Id}\"",html);
  Assert.Contains(state=="running"?"正在准备下一步…":"已完成",html);Assert.DoesNotContain("正在看…",html);
  if(request.Answer.Length>0)Assert.Single(Regex.Matches(html,Regex.Escape(request.Answer)));
 }
 [Theory][InlineData("private")][InlineData("group")]
 public async Task Switching_conversation_shows_spinner_instead_of_empty_welcome_and_background_refresh_keeps_history(string kind)
 {
  var view=new AgentConversationView(new(){Id=Guid.NewGuid(),Kind=kind},[Turn("ready","已经加载的消息")],[]);
  var loading=await Conversation(view,loading:true,emptyView:true);
  Assert.Contains("class=\"conversation-loading\"",loading);Assert.Contains("aria-busy=\"true\"",loading);
  Assert.Contains("正在加载会话",loading);Assert.Contains("operation-spinner",loading);
  Assert.DoesNotContain("有什么可以帮你",loading);Assert.DoesNotContain("已经加载的消息",loading);
  var refreshing=await Conversation(view,loading:true);
  Assert.DoesNotContain("class=\"conversation-loading\"",refreshing);Assert.Contains("已经加载的消息",refreshing);
  var failed=await Conversation(view,emptyView:true);
  Assert.Contains("重新加载会话",failed);Assert.DoesNotContain("有什么可以帮你",failed);
 }
 [Fact]public async Task Transient_refresh_hint_is_delayed_and_keeps_the_existing_reply()
 {
  var view=new AgentConversationView(new(){Id=Guid.NewGuid(),Kind="private"},[Turn("ready","已经保存的结果")],[]);
  var brief=await Conversation(view,failures:1);Assert.DoesNotContain("进度暂时无法更新",brief);Assert.Contains("已经保存的结果",brief);
  var repeated=await Conversation(view,failures:3);Assert.Contains("进度暂时无法更新，正在自动重试；无需重新发送消息。",repeated);Assert.Contains("已经保存的结果",repeated);
  Assert.DoesNotContain("数据已被其他操作更新",repeated);
 }
 [Theory][InlineData("private","sending")][InlineData("group","sending")][InlineData("private","failed")][InlineData("group","failed")][InlineData("private","accepted")][InlineData("group","accepted")]
 public async Task Optimistic_message_renders_before_server_history_and_reports_delivery_separately(string kind,string state)
 {
  var user=Guid.NewGuid();var chat=Guid.NewGuid();var key=Guid.NewGuid();var view=new AgentConversationView(new(){Id=chat,Kind=kind,OwnerId=user},[],[]){ViewerId=user,Members=[new(user,"发送人",true,0)]};
  var html=await Conversation(view,pending:outbox=>{
   var message=outbox.Add(chat,user,"发送人",kind=="group",new(key,"刚刚提交的消息",kind=="private",user,[new(Guid.NewGuid(),"附件.txt",4,"hash",()=>new MemoryStream())]),[]);
   outbox.Add(chat,Guid.NewGuid(),"其他人",true,new(Guid.NewGuid(),"其他账号待发消息",false,Guid.NewGuid(),[]),[]);
   if(state=="failed"){outbox.Fail(message,"连接中断");outbox.Finish(message);}
   if(state=="accepted"){outbox.Accept(message);outbox.Finish(message);}
  });
  Assert.Single(Regex.Matches(html,Regex.Escape($"id=\"message-{key}\"")));Assert.Contains("刚刚提交的消息",html);Assert.Contains("附件.txt",html);Assert.DoesNotContain("其他账号待发消息",html);
  var label=state=="sending"?"发送中…":state=="failed"?"未确认发送":"已发送";
  Assert.Contains($"title=\"{label}\"",html);Assert.Contains($"aria-label=\"{label}\"",html);Assert.DoesNotContain($">{label}</span>",html);Assert.DoesNotContain("已纳入本轮请求",html);
  Assert.Contains(state=="sending"?"operation-spinner":"<svg",html);
  if(state=="failed"){Assert.Contains("连接中断",html);Assert.Contains("重试",html);}
  var textarea=Regex.Match(html,"<textarea[^>]*>").Value;Assert.NotEmpty(textarea);Assert.DoesNotContain("disabled",textarea);
 }
 static async Task<string> Conversation(AgentConversationView view,bool loading=false,bool emptyView=false,int failures=0,Action<ConversationOutbox>? pending=null)
 {
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  using var outbox=new ConversationOutbox();pending?.Invoke(outbox);
  await using var services=new ServiceCollection().AddTestWebAssets().AddSingleton(outbox).AddSingleton(new CircuitConnectionState()).AddLogging().AddSingleton<IErrorBoundaryLogger>(new SourceBoundaryLogger()).AddSingleton(text).AddSingleton<IJSRuntime>(new Js())
   .AddSingleton<NavigationManager>(new SourceNavigation()).AddSingleton(new WorkspaceDrafts()).AddSingleton<IImageOptimizer,MonoFlow.Infrastructure.ImageOptimizer>().AddSingleton(new ConversationAttachmentService(null!,null!))
   .AddSingleton(new CircuitUser(null!,null!)).AddSingleton(new AgentRunService(null!,NullLogger<AgentRunService>.Instance)).AddSingleton(new AgentService(null!,null!,null!)).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  return await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<SourceConversationProbe>(ParameterView.FromDictionary(new Dictionary<string,object?>{["FixtureView"]=view,["Id"]=view.Conversation.Id,["FixtureLoading"]=loading,["FixtureEmptyView"]=emptyView,["FixtureFailures"]=failures}))).ToHtmlString()));
 }
 // Render the real private/group page with a fixed view, without a database or model call.
 public sealed class SourceConversationProbe:Xiaoyi
 {
  [Parameter]public AgentConversationView FixtureView{get;set;}=null!;
  [Parameter]public bool FixtureLoading{get;set;}
  [Parameter]public bool FixtureEmptyView{get;set;}
  [Parameter]public int FixtureFailures{get;set;}
  protected override Task OnParametersSetAsync()
  {
   const BindingFlags fields=BindingFlags.Instance|BindingFlags.NonPublic;
   typeof(Xiaoyi).GetField("view",fields)!.SetValue(this,FixtureEmptyView?null:FixtureView);
   typeof(Xiaoyi).GetField("loading",fields)!.SetValue(this,FixtureLoading);
   typeof(Xiaoyi).GetField("allowed",fields)!.SetValue(this,true);
   typeof(Xiaoyi).GetField("refreshFailures",fields)!.SetValue(this,FixtureFailures);
   return Task.CompletedTask;
  }
 }
 sealed class SourceBoundaryLogger:IErrorBoundaryLogger{public ValueTask LogErrorAsync(Exception exception)=>ValueTask.CompletedTask;}
 sealed class SourceNavigation:NavigationManager{public SourceNavigation()=>Initialize("http://localhost/","http://localhost/xiaoyi");protected override void NavigateToCore(string uri,bool forceLoad){}}
}
