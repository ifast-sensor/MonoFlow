using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
#pragma warning disable BL0006 // Exercise the actual composer event callbacks without a server or database.
public sealed partial class ConversationComposerSuggestionTests
{
 [Fact]public async Task Suggestion_is_only_a_placeholder_until_accepted_and_accepting_never_sends()
 {
  await using var h=new Harness();await h.Mount();
  Assert.Equal("查看订单交付进度",await h.Placeholder());Assert.Equal("",h.Composer.Text);Assert.False(h.Drafts.Any);
  await h.Click("data-conversation-accept");
  Assert.Equal("查看订单交付进度",h.Composer.Text);Assert.Equal(["查看订单交付进度"],h.Changes);Assert.Empty(h.Sent);Assert.True(h.Drafts.Any);Assert.False(await h.HasAccept());
  await h.Click("data-conversation-send");Assert.Equal("查看订单交付进度",Assert.Single(h.Sent).Text);
 }
 [Theory][InlineData("已有草稿")][InlineData(" ")]
 public async Task Existing_input_is_preserved_and_has_no_accept_button(string draft)
 {
  await using var h=new Harness();await h.Mount(new(){["Text"]=draft});
  Assert.False(await h.HasAccept());Assert.Equal(draft,h.Composer.Text);Assert.Empty(h.Sent);Assert.NotEqual("查看订单交付进度",await h.Placeholder());
 }
 [Theory][InlineData("Processing",true)][InlineData("Running",true)][InlineData("AgentReady",false)]
 public async Task Busy_or_unavailable_composer_does_not_offer_acceptance(string property,bool value)
 {
  await using var h=new Harness();await h.Mount(new(){[property]=value});Assert.False(await h.HasAccept());Assert.Empty(h.Sent);
 }
 [Fact]public async Task Group_processing_hides_the_previous_suggestion_and_a_new_reply_never_overwrites_typing()
 {
  await using var h=new Harness();await h.Mount(new(){["Group"]=true,["Running"]=true});Assert.False(await h.HasAccept());
  await h.Input("正在补充的内容");await h.Update(new(){["Running"]=false,["Suggestions"]=new[]{"新的后续问题"}});
  Assert.Equal("正在补充的内容",h.Composer.Text);Assert.False(await h.HasAccept());Assert.Empty(h.Sent);
  await h.Input("");Assert.Equal("新的后续问题",await h.Placeholder());await h.Click("data-conversation-accept");Assert.Equal("新的后续问题",h.Composer.Text);Assert.Empty(h.Sent);
 }
 [Fact]public async Task A_new_suggestion_updates_only_the_empty_composer_and_an_empty_list_restores_the_hint()
 {
  await using var h=new Harness();await h.Mount();await h.Update(new(){["Suggestions"]=new[]{"准备合同草稿"}});
  Assert.Equal("准备合同草稿",await h.Placeholder());Assert.Equal("",h.Composer.Text);Assert.False(h.Drafts.Any);
  await h.Update(new(){["Suggestions"]=Array.Empty<string>()});Assert.False(await h.HasAccept());Assert.NotEqual("准备合同草稿",await h.Placeholder());
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Running_composer_switches_one_action_between_stop_and_send_for_private_and_group_messages(bool group)
 {
  var stopped=0;await using var h=new Harness();await h.Mount(new(){["Group"]=group,["Running"]=true,["CanStop"]=true,["CanAppend"]=true,["Stopped"]=EventCallback.Factory.Create(h,()=>stopped++)});
  Assert.Equal("True",await h.ButtonAttribute("data-conversation-send","hidden"));Assert.Equal("True",await h.ButtonAttribute("data-conversation-send","disabled"));Assert.True(await h.HasButton("data-conversation-stop"));Assert.False(await h.InputIsDisabled());
  await h.Input("只保留代表规格");Assert.Equal(group?"发送消息":"追加指令",await h.ButtonAttribute("data-conversation-send","title"));Assert.Null(await h.ButtonAttribute("data-conversation-send","disabled"));Assert.Null(await h.ButtonAttribute("data-conversation-send","hidden"));Assert.False(await h.HasButton("data-conversation-stop"));
  await h.Click("data-conversation-send");Assert.Equal("只保留代表规格",Assert.Single(h.Sent).Text);Assert.Equal(0,stopped);
  await h.Reset();Assert.True(await h.HasButton("data-conversation-stop"));Assert.Equal("True",await h.ButtonAttribute("data-conversation-send","hidden"));
  await h.Input("先别保存");await h.Input(" \n");Assert.True(await h.HasButton("data-conversation-stop"));await h.Click("data-conversation-stop");Assert.Equal(1,stopped);Assert.Single(h.Sent);
  await h.Input("停止后再继续");Assert.True(await h.HasButton("data-conversation-stop"));Assert.Equal("True",await h.ButtonAttribute("data-conversation-send","disabled"));
  await h.Update(new(){["Running"]=false});Assert.False(await h.HasButton("data-conversation-stop"));Assert.Null(await h.ButtonAttribute("data-conversation-send","hidden"));Assert.Equal("停止后再继续",h.Composer.Text);
 }
 [Fact]public async Task Runs_without_live_input_allow_drafts_but_cannot_accept_private_supplements()
 {
  await using var h=new Harness();await h.Mount(new(){["Running"]=true,["CanStop"]=true});await h.Input("先别保存");Assert.False(await h.InputIsDisabled());Assert.Equal("True",await h.ButtonAttribute("data-conversation-send","disabled"));Assert.True(await h.HasButton("data-conversation-stop"));Assert.Equal("True",await h.ButtonAttribute("data-conversation-send","hidden"));
 }
 [Fact]public async Task Group_send_keeps_sender_identity_without_changing_the_active_executor()
 {
  var user=Guid.NewGuid();var executor=Guid.NewGuid();await using var h=new Harness();await h.Mount(new(){["Group"]=true,["ViewerId"]=user,["Running"]=true,["CanStop"]=true,["CanAppend"]=true,["RunningExecutor"]=executor});await h.Input("补充同一次请求");Assert.Equal("发送消息",await h.ButtonAttribute("data-conversation-send","title"));await h.Click("data-conversation-send");Assert.Equal(user,Assert.Single(h.Sent).Executor);
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Both_composers_use_the_same_confirmation_picker_and_block_changes_while_running(bool group)
 {
  var changes=new List<string>();await using var h=new Harness();await h.Mount(new(){["Group"]=group,["ConfirmationModeChanged"]=EventCallback.Factory.Create<string>(h,(string value)=>changes.Add(value))});
  var picker=await h.ConfirmationPicker();Assert.Equal(group,picker.Group);Assert.False(picker.Disabled);
  await h.Dispatcher.InvokeAsync(()=>picker.ModeChanged.InvokeAsync("automatic"));Assert.Equal(new[]{"automatic"},changes);
  await h.Update(new(){["Running"]=true});picker=await h.ConfirmationPicker();Assert.True(picker.Disabled);
  await h.Dispatcher.InvokeAsync(()=>picker.ModeChanged.InvokeAsync("manual"));Assert.Single(changes);
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Confirmation_selection_is_visible_while_saving_and_uses_the_saved_result(bool saved)
 {
  var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var calls=0;
  await using var h=new Harness();await h.Mount(new(){["Group"]=true,["ConfirmationModeChanged"]=EventCallback.Factory.Create<string>(h,async(string mode)=>{calls++;started.SetResult();await gate.Task;if(saved)await h.Update(new(){["ConfirmationMode"]=mode});})});
  var selecting=h.SelectConfirmation("automatic");await started.Task;
  Assert.Equal("自动处理（必要时询问）",await h.ConfirmationLabel());
  await h.Update(new(){["Processing"]=true});Assert.Equal("自动处理（必要时询问）",await h.ConfirmationLabel());
  gate.SetResult();await selecting;await h.Update(new(){["Processing"]=false});
  Assert.Equal(saved?"自动处理（必要时询问）":"每次询问",await h.ConfirmationLabel());Assert.Equal(1,calls);
 }
 [Fact]public async Task Pending_send_allows_the_next_draft_and_late_acknowledgement_does_not_clear_it()
 {
  var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  await using var h=new Harness();await h.Mount(new(){["Submitted"]=EventCallback.Factory.Create<ConversationComposerSubmission>(h,async(ConversationComposerSubmission value)=>{h.Sent.Add(value);await h.Reset();started.SetResult();await gate.Task;})});
  await h.Input("第一条消息");var sending=h.Click("data-conversation-send");await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
  try{
   Assert.Equal("",h.Composer.Text);Assert.False(await h.InputIsDisabled());await h.Input("正在写下一条");
   Assert.Equal("True",await h.ButtonAttribute("data-conversation-send","disabled"));Assert.Equal("第一条消息",Assert.Single(h.Sent).Text);
  }finally{gate.TrySetResult();await sending;}
  Assert.Equal("正在写下一条",h.Composer.Text);Assert.True(h.Drafts.Any);Assert.Null(await h.ButtonAttribute("data-conversation-send","disabled"));
 }
 [Theory][InlineData(false)][InlineData(true)]public async Task Queued_delivery_allows_three_sends_and_preserves_the_next_draft(bool group)
 {
  using var outbox=new ConversationOutbox();var chat=Guid.NewGuid();var user=Guid.NewGuid();var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var delivered=new List<string>();
  await using var h=new Harness();await h.Mount(new(){["Group"]=group,["Running"]=true,["CanAppend"]=true,["CanStop"]=true,["Submitted"]=EventCallback.Factory.Create<ConversationComposerSubmission>(h,async(ConversationComposerSubmission value)=>{
   h.Sent.Add(value);var pending=outbox.Add(chat,user,"",group,value,[]);await h.Reset();outbox.Schedule(pending,async(m,ct)=>{await release.Task.WaitAsync(ct);delivered.Add(m.Submission.Text);outbox.Accept(m);});
  })});
  foreach(var text in new[]{"第一条补充","第二条补充","第三条补充"}){await h.Input(text);Assert.Null(await h.ButtonAttribute("data-conversation-send","disabled"));await h.Click("data-conversation-send");Assert.Equal("",h.Composer.Text);Assert.True(await h.HasButton("data-conversation-stop"));}
  Assert.Equal(3,h.Sent.Select(m=>m.Key).Distinct().Count());Assert.Empty(delivered);await h.Input("下一条草稿");release.SetResult();await outbox.WhenIdleAsync(chat,user);
  Assert.Equal(h.Sent.Select(m=>m.Text),delivered);Assert.Equal("下一条草稿",h.Composer.Text);Assert.True(h.Drafts.Any);
 }
 sealed class Harness:Renderer
 {
  readonly ServiceProvider services;int root;public ConversationComposer Composer{get;private set;}=null!;
  public WorkspaceDrafts Drafts=>services.GetRequiredService<WorkspaceDrafts>();public List<string> Changes{get;}=[];public List<ConversationComposerSubmission> Sent{get;}=[];
  public int FocusCalls=>((Js)services.GetRequiredService<IJSRuntime>()).FocusCalls;
  public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
  public Harness():this(Services()){}Harness(ServiceProvider provider):base(provider,NullLoggerFactory.Instance){services=provider;}
  static ServiceProvider Services(){var js=new Js();var text=new UiText(null!,null!,new LanguageNotifications(),js,NullLogger<UiText>.Instance);return new ServiceCollection().AddTestWebAssets().AddSingleton<IJSRuntime>(js).AddSingleton(text).AddSingleton<NavigationManager>(new Navigation()).AddSingleton(new WorkspaceDrafts()).AddSingleton<IImageOptimizer,MonoFlow.Infrastructure.ImageOptimizer>().AddSingleton(new ConversationAttachmentService(null!,null!)).BuildServiceProvider();}
  public Task Mount(Dictionary<string,object?>? overrides=null)=>Dispatcher.InvokeAsync(async()=>{
   Composer=(ConversationComposer)InstantiateComponent(typeof(ConversationComposer));root=AssignRootComponentId(Composer);
   var parameters=new Dictionary<string,object?>{{"ConversationId",Guid.NewGuid()},{"AgentReady",true},{"Suggestions",new[]{"查看订单交付进度","准备合同草稿"}},{"TextChanged",EventCallback.Factory.Create<string>(this,(string text)=>Changes.Add(text))},{"Submitted",EventCallback.Factory.Create<ConversationComposerSubmission>(this,(ConversationComposerSubmission value)=>Sent.Add(value))}};
   foreach(var (key,value) in overrides??[])parameters[key]=value;
   await RenderRootComponentAsync(root,ParameterView.FromDictionary(parameters));
   typeof(ConversationComposer).GetField("inputElement",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(Composer,new ElementReference("qa",new WebElementReferenceContext(services.GetRequiredService<IJSRuntime>())));
  });
  public Task Update(Dictionary<string,object?> values)=>Dispatcher.InvokeAsync(()=>RenderRootComponentAsync(root,ParameterView.FromDictionary(values)));
  public Task<ConversationConfirmationPicker> ConfirmationPicker()=>Dispatcher.InvokeAsync(()=>{var frames=GetCurrentRenderTreeFrames(root);return Assert.Single(frames.Array.Take(frames.Count).Where(f=>f.FrameType==RenderTreeFrameType.Component).Select(f=>f.Component).OfType<ConversationConfirmationPicker>());});
  int PickerId(){var frames=GetCurrentRenderTreeFrames(root);return frames.Array.Take(frames.Count).Single(f=>f.FrameType==RenderTreeFrameType.Component&&f.Component is ConversationConfirmationPicker).ComponentId;}
  public Task<string> ConfirmationLabel()=>Dispatcher.InvokeAsync(()=>{var frames=GetCurrentRenderTreeFrames(PickerId());for(var i=0;i<frames.Count;i++)if(frames.Array[i].FrameType==RenderTreeFrameType.Element&&frames.Array[i].ElementName=="summary")return string.Concat(frames.Array.Skip(i+1).Take(frames.Array[i].ElementSubtreeLength-1).Where(f=>f.FrameType==RenderTreeFrameType.Text).Select(f=>f.TextContent));throw new InvalidOperationException("Missing confirmation summary");});
  public Task SelectConfirmation(string mode)=>Dispatcher.InvokeAsync(()=>{var frames=GetCurrentRenderTreeFrames(PickerId());for(var i=0;i<frames.Count;i++)if(frames.Array[i].FrameType==RenderTreeFrameType.Element&&frames.Array[i].ElementName=="button"){bool match=false;ulong click=0;for(var j=i+1;j<frames.Count&&frames.Array[j].FrameType==RenderTreeFrameType.Attribute;j++){var f=frames.Array[j];match|=f.AttributeName=="data-confirmation-mode"&&Equals(f.AttributeValue,mode);if(f.AttributeName=="onclick")click=f.AttributeEventHandlerId;}if(match)return DispatchEventAsync(click,null,new MouseEventArgs());}throw new InvalidOperationException("Missing confirmation option");});
  public Task<bool> HasAccept()=>Dispatcher.InvokeAsync(()=>Button("data-conversation-accept")!=0);
  public Task<bool> HasButton(string marker)=>Dispatcher.InvokeAsync(()=>Button(marker)!=0);
  public Task<bool> InputIsDisabled()=>Dispatcher.InvokeAsync(()=>Attributes("textarea").Any(f=>f.AttributeName=="disabled"&&Equals(f.AttributeValue,true)));
  public Task<string?> ButtonAttribute(string marker,string attribute)=>Dispatcher.InvokeAsync(()=>Attributes("button",marker).FirstOrDefault(f=>f.AttributeName==attribute).AttributeValue?.ToString());
  IEnumerable<RenderTreeFrame> Attributes(string element,string? marker=null){var frames=GetCurrentRenderTreeFrames(root);for(var i=0;i<frames.Count;i++){if(frames.Array[i].FrameType!=RenderTreeFrameType.Element||frames.Array[i].ElementName!=element)continue;var list=new List<RenderTreeFrame>();for(var j=i+1;j<frames.Count&&frames.Array[j].FrameType==RenderTreeFrameType.Attribute;j++)list.Add(frames.Array[j]);if(marker is null||list.Any(f=>f.AttributeName==marker))return list;}return [];}
  public Task Click(string marker,string? value=null)=>Dispatcher.InvokeAsync(()=>{var id=Button(marker,value);Assert.NotEqual(0UL,id);return DispatchEventAsync(id,null,new MouseEventArgs());});
  public Task Input(string value)=>InputEvent("oninput",new ChangeEventArgs{Value=value});
  public Task Reset()=>Dispatcher.InvokeAsync(()=>Composer.MarkSent());
  public Task Key(string key)=>InputEvent("onkeydown",new KeyboardEventArgs{Key=key});
  public Task<string[]> Candidates()=>Dispatcher.InvokeAsync(()=>{var frames=GetCurrentRenderTreeFrames(root);return frames.Array.Take(frames.Count).Where(f=>f.FrameType==RenderTreeFrameType.Attribute&&f.AttributeName=="data-conversation-mention").Select(f=>f.AttributeValue!.ToString()!).ToArray();});
  public Task Paste()=>InputEvent("onpaste",new ClipboardEventArgs());
  Task InputEvent(string name,EventArgs args)=>Dispatcher.InvokeAsync(()=>{var frames=GetCurrentRenderTreeFrames(root);for(var i=0;i<frames.Count;i++)if(frames.Array[i].FrameType==RenderTreeFrameType.Element&&frames.Array[i].ElementName=="textarea")for(var j=i+1;j<frames.Count&&frames.Array[j].FrameType==RenderTreeFrameType.Attribute;j++)if(frames.Array[j].AttributeName==name)return DispatchEventAsync(frames.Array[j].AttributeEventHandlerId,null,args);throw new InvalidOperationException("Missing input event: "+name);});
  public Task<string?> Placeholder()=>Dispatcher.InvokeAsync(()=>{var frames=GetCurrentRenderTreeFrames(root);for(var i=0;i<frames.Count;i++)if(frames.Array[i].FrameType==RenderTreeFrameType.Element&&frames.Array[i].ElementName=="textarea")for(var j=i+1;j<frames.Count&&frames.Array[j].FrameType==RenderTreeFrameType.Attribute;j++)if(frames.Array[j].AttributeName=="placeholder")return frames.Array[j].AttributeValue?.ToString();return null;});
  ulong Button(string marker,string? value=null){var frames=GetCurrentRenderTreeFrames(root);for(var i=0;i<frames.Count;i++){if(frames.Array[i].FrameType!=RenderTreeFrameType.Element||frames.Array[i].ElementName!="button")continue;var match=false;ulong id=0;for(var j=i+1;j<frames.Count&&frames.Array[j].FrameType==RenderTreeFrameType.Attribute;j++){var f=frames.Array[j];match|=f.AttributeName==marker&&(value is null||Equals(f.AttributeValue?.ToString(),value));if(f.AttributeName=="onclick")id=f.AttributeEventHandlerId;}if(match)return id;}return 0;}
  protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Task.CompletedTask;
  protected override void HandleException(Exception ex)=>throw new InvalidOperationException("Composer rendering failed",ex);
  public new async ValueTask DisposeAsync(){await Dispatcher.InvokeAsync(()=>base.Dispose());await services.DisposeAsync();}
 }
 sealed class Navigation:NavigationManager{public Navigation()=>Initialize("http://localhost/","http://localhost/xiaoyi/test");protected override void NavigateToCore(string uri,bool forceLoad){}protected override void SetNavigationLockState(bool value){}}
 sealed class Js:IJSRuntime{public int FocusCalls;public ValueTask<T> InvokeAsync<T>(string id,object?[]? args){if(id=="Blazor._internal.domWrapper.focus")FocusCalls++;return ValueTask.FromResult(id=="import"?(T)(object)new RenderingAssets.UnsupportedModule():default(T)!);}public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);}
}
#pragma warning restore BL0006
