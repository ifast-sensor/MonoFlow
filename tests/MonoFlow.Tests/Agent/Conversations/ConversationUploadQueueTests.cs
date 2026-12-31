using System.Globalization;
using System.Reflection;
using System.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Files;
using Xunit;
namespace MonoFlow.Tests;
#pragma warning disable BL0006 // Minimal renderer exercises component callbacks and asynchronous queue lifetime.
public sealed class ConversationUploadQueueTests
{
 [Fact]public async Task Composer_keeps_text_input_enabled_while_uploads_block_sending()
 {
  await using var harness=new Harness();var composer=await harness.MountComposer();var upload=Field<ConversationFileUpload>(composer,"files");var first=new BrowserFile("typing.txt",new string('c',140000),blocked:true);
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,ActiveInput(upload),first));await first.Stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
  await harness.Dispatcher.InvokeAsync(()=>(Task)typeof(ConversationComposer).GetMethod("Input",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(composer,["上传时继续输入文字"])!);
  Assert.Equal("上传时继续输入文字",composer.Text);Assert.False((bool)typeof(ConversationComposer).GetProperty("CanSend",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(composer)!);Assert.False(await harness.Dispatcher.InvokeAsync(harness.TextareaDisabled));
  first.Stream.Release.TrySetResult();await WaitReady(harness,upload);Assert.Equal("上传时继续输入文字",composer.Text);Assert.True((bool)typeof(ConversationComposer).GetProperty("CanSend",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(composer)!);
 }
 [Fact]public async Task Upload_callback_returns_before_transfer_and_a_second_batch_preserves_the_first_input()
 {
  await using var harness=new Harness();var upload=await harness.Mount();var first=new BrowserFile("first.txt",new string('a',140000),blocked:true);var second=new BrowserFile("second.md","second batch");var original=ActiveInput(upload);
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,original,first));await first.Stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
  Assert.True(upload.Uploading);Assert.False(upload.Ready);var replacement=ActiveInput(upload);Assert.NotEqual(original,replacement);Assert.Contains(original,InputIds(upload));
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,replacement,second));Assert.Contains(original,InputIds(upload));Assert.True(upload.Uploading);Assert.False(upload.Ready);
  first.Stream.Release.TrySetResult();await WaitReady(harness,upload);Assert.Equal(new[]{"first.txt","second.md"},upload.Uploads.Select(f=>f.Name));Assert.Equal(1,first.Opens);Assert.Equal(1,second.Opens);
  using(var stream=upload.Uploads[0].OpenRead()){Assert.Equal(first.Size,stream.Length);}Assert.Equal(3,InputIds(upload).Count);
  var sources=upload.Uploads.Select(f=>f.OpenRead()).Cast<FileStream>().ToArray();var paths=sources.Select(s=>s.Name).ToArray();foreach(var source in sources)source.Dispose();await harness.Dispatcher.InvokeAsync(upload.Clear);Assert.All(paths,p=>Assert.False(File.Exists(p)));Assert.False(upload.HasFiles);
 }
 [Fact]public async Task Removing_an_active_upload_cancels_it_and_allows_later_files_to_finish()
 {
  await using var harness=new Harness();var upload=await harness.Mount();var first=new BrowserFile("cancel.txt",new string('b',140000),blocked:true);var second=new BrowserFile("remaining.md","kept");var original=ActiveInput(upload);
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,original,first,second));await first.Stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
  var list=(System.Collections.IList)typeof(ConversationFileUpload).GetField("items",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(upload)!;var item=list[0];
  await harness.Dispatcher.InvokeAsync(()=>typeof(ConversationFileUpload).GetMethod("Remove",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(upload,[item]));await WaitReady(harness,upload);Assert.Equal("remaining.md",Assert.Single(upload.Uploads).Name);Assert.True(first.Stream.Cancelled);Assert.Equal(3,InputIds(upload).Count);
 }
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Clearing_or_disposing_an_active_batch_cancels_without_starting_waiting_files(bool dispose)
 {
  await using var harness=new Harness();var upload=await harness.Mount();var first=new BrowserFile("cancel.txt",new string('b',140000),blocked:true);var second=new BrowserFile("waiting.md","not started");
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,ActiveInput(upload),first,second));await first.Stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
  await harness.Dispatcher.InvokeAsync(()=>{if(dispose)upload.Dispose();else upload.Clear();});
  for(var i=0;i<100&&!first.Stream.Cancelled;i++)await Task.Delay(10);
  Assert.True(first.Stream.Cancelled);Assert.False(upload.HasFiles);Assert.False(upload.Uploading);Assert.Empty(upload.Uploads);Assert.Equal(0,second.Opens);
 }
 [Fact]public async Task Detached_message_files_survive_draft_clear_and_disposal_until_acknowledged()
 {
  await using var harness=new Harness();var upload=await harness.Mount();var file=new BrowserFile("pending.txt","keep until acknowledged");
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,ActiveInput(upload),file));await WaitReady(harness,upload);
  var files=upload.Uploads;var staged=await harness.Dispatcher.InvokeAsync(upload.DetachReady);Assert.False(upload.HasFiles);
  using var outbox=new ConversationOutbox();var message=outbox.Add(Guid.NewGuid(),Guid.NewGuid(),"作者",true,new(Guid.NewGuid(),"消息",false,Guid.NewGuid(),files),staged);
  await harness.Dispatcher.InvokeAsync(()=>{upload.Clear();upload.Dispose();});
  using(var stream=Assert.Single(files).OpenRead())Assert.Equal(file.Size,stream.Length);
  outbox.Fail(message,"连接中断");outbox.Finish(message);Assert.True(File.Exists(Assert.Single(staged).Path));Assert.True(outbox.Retry(message));
  using(var stream=Assert.Single(files).OpenRead())Assert.Equal(file.Size,stream.Length);
  outbox.Accept(message);outbox.Finish(message);Assert.False(File.Exists(Assert.Single(staged).Path));
 }
 [Fact]public async Task Sources_append_independently_and_cancel_keeps_the_previous_batch()
 {
  await using var harness=new Harness();var upload=await harness.Mount();
  var camera=ActiveInput(upload,"Camera");var album=ActiveInput(upload,"Album");var file=ActiveInput(upload);
  var first=new BrowserFile("camera.jpg","",blocked:true,data:await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,"Fixtures","product.jpg")));
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,camera,first));await first.Stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
  Assert.NotEqual(camera,ActiveInput(upload,"Camera"));Assert.Equal(album,ActiveInput(upload,"Album"));Assert.Contains(camera,InputIds(upload));
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,album)); // cancelling the native chooser supplies no files
  Assert.Equal(album,ActiveInput(upload,"Album"));Assert.Contains(camera,InputIds(upload));
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,album,new BrowserFile("album.png","",data:File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","product.png")))));
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,file,new BrowserFile("third.txt","document content")));
  first.Stream.Release.TrySetResult();await WaitReady(harness,upload);
  Assert.Equal(new[]{"camera.jpg","album.png","third.txt"},upload.Uploads.Select(f=>f.Name));Assert.Equal(3,InputIds(upload).Count);
 }
 [Fact]public async Task Rejected_batch_releases_its_input_without_discarding_ready_files()
 {
  await using var harness=new Harness();var upload=await harness.Mount();
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,ActiveInput(upload),new BrowserFile("kept.txt","keep")));await WaitReady(harness,upload);
  var rejected=ActiveInput(upload,"Album");
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,rejected,Enumerable.Range(0,FileUploadLimits.MessageFiles).Select(i=>(IBrowserFile)new BrowserFile($"{i}.txt",i.ToString())).ToArray()));
  Assert.Single(upload.Uploads);Assert.DoesNotContain(rejected,InputIds(upload));Assert.Equal(3,InputIds(upload).Count);
 }
 [Fact]public async Task Two_batches_fill_the_message_quota_and_stay_sendable()
 {
  await using var harness=new Harness();var upload=await harness.Mount();
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,ActiveInput(upload),Batch(12)));await WaitReady(harness,upload);
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,ActiveInput(upload),Batch(8,12)));await WaitReady(harness,upload);
  Assert.Equal(FileUploadLimits.MessageFiles,upload.Uploads.Count);Assert.True(upload.Ready);Assert.Null(Field<string>(upload,"error"));
 }
 [Fact]public async Task Over_quota_batch_keeps_the_selection_and_reports_the_remaining_allowance()
 {
  await using var harness=new Harness();var upload=await harness.Mount();
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,ActiveInput(upload),Batch(18)));await WaitReady(harness,upload);
  var rejected=ActiveInput(upload,"Album");
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,rejected,Batch(3,18)));
  Assert.Equal(18,upload.Uploads.Count);Assert.True(upload.Ready);Assert.DoesNotContain(rejected,InputIds(upload));
  Assert.Equal(Text("每条消息最多 {0} 个附件，已选 {1} 个，还可添加 {2} 个。",FileUploadLimits.MessageFiles,18,2),Field<string>(upload,"error"));
 }
 [Fact]public async Task Saved_attachments_do_not_consume_the_next_batch_quota()
 {
  await using var harness=new Harness();var upload=await harness.Mount();
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,ActiveInput(upload),Batch(FileUploadLimits.MessageFiles)));await WaitReady(harness,upload);
  var state=typeof(ConversationFileUpload).GetNestedType("UploadState",BindingFlags.NonPublic)!;
  foreach(var item in Field<System.Collections.IList>(upload,"items"))item.GetType().GetProperty("State")!.SetValue(item,Enum.Parse(state,"Saved"));
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,ActiveInput(upload),new BrowserFile("next.txt","next batch")));await WaitReady(harness,upload);
  Assert.Equal("next.txt",Assert.Single(upload.Uploads).Name);Assert.Null(Field<string>(upload,"error"));
 }
 [Fact]public async Task Failed_transfer_retains_its_source_for_retry_and_releases_it_after_success()
 {
  await using var harness=new Harness();var upload=await harness.Mount();var id=ActiveInput(upload);var file=new BrowserFile("retry.txt","retry content",failOnce:true);
  await harness.Dispatcher.InvokeAsync(()=>Add(upload,id,file));
  for(var i=0;i<100&&upload.Uploading;i++)await Task.Delay(10);
  Assert.False(upload.Uploading);Assert.False(upload.Ready);Assert.Contains(id,InputIds(upload));
  var item=Field<System.Collections.IList>(upload,"items")[0];
  await harness.Dispatcher.InvokeAsync(()=>typeof(ConversationFileUpload).GetMethod("Retry",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(upload,[item]));
  await WaitReady(harness,upload);Assert.Equal(2,file.Opens);Assert.Single(upload.Uploads);Assert.DoesNotContain(id,InputIds(upload));Assert.Equal(3,InputIds(upload).Count);
 }
 static T Field<T>(object value,string name)=>(T)value.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(value)!;
 static readonly ResourceManager Resources=new("MonoFlow.Web.Resources.Interface",typeof(UiText).Assembly);
 static string Text(string key,params object[] values)=>string.Format(CultureInfo.InvariantCulture,Resources.GetString(key,CultureInfo.GetCultureInfo("zh-CN"))!,values);
 static IBrowserFile[] Batch(int count,int start=0)=>Enumerable.Range(start,count).Select(i=>(IBrowserFile)new BrowserFile($"{i}.txt",i.ToString())).ToArray();
 static FileSourcePicker Picker(ConversationFileUpload upload)=>Field<FileSourcePicker>(upload,"picker");
 static string ActiveInput(ConversationFileUpload upload,string source="File")
 {
  var input=Inputs(upload).Last(i=>i.GetType().GetProperty("Source")!.GetValue(i)!.ToString()==source);
  return (string)input.GetType().GetProperty("Id")!.GetValue(input)!;
 }

 static object[] Inputs(ConversationFileUpload upload)=>((System.Collections.IEnumerable)typeof(FileSourcePicker).GetField("inputs",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(Picker(upload))!).Cast<object>().ToArray();
 static IReadOnlyList<string> InputIds(ConversationFileUpload upload)=>Inputs(upload).Select(i=>(string)i.GetType().GetProperty("Id")!.GetValue(i)!).ToArray();
 static Task Add(ConversationFileUpload upload,string input,params IBrowserFile[] files)=>(Task)typeof(FileSourcePicker).GetMethod("OnSelectedAsync",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(Picker(upload),[input,new InputFileChangeEventArgs(files)])!;
 static async Task WaitReady(Harness harness,ConversationFileUpload upload){for(var i=0;i<100;i++){if(await harness.Dispatcher.InvokeAsync(()=>upload.Ready))return;await Task.Delay(10);}Assert.True(upload.Ready);}
 sealed class Harness:Renderer
 {
  readonly ServiceProvider services;int composerId;public override Dispatcher Dispatcher{get;}=Dispatcher.CreateDefault();
  public Harness():this(Services()){}Harness(ServiceProvider provider):base(provider,NullLoggerFactory.Instance){services=provider;}
  static ServiceProvider Services(){var js=new Js();var text=new UiText(null!,null!,new LanguageNotifications(),js,NullLogger<UiText>.Instance);return new ServiceCollection().AddTestWebAssets().AddSingleton<IJSRuntime>(js).AddSingleton(text).AddSingleton<NavigationManager>(new Navigation()).AddSingleton(new WorkspaceDrafts()).AddSingleton<IImageOptimizer,MonoFlow.Infrastructure.ImageOptimizer>().AddSingleton(new ConversationAttachmentService(null!,null!)).BuildServiceProvider();}
  public Task<ConversationFileUpload> Mount()=>Dispatcher.InvokeAsync(async()=>{var c=(ConversationFileUpload)InstantiateComponent(typeof(ConversationFileUpload));var id=AssignRootComponentId(c);await RenderRootComponentAsync(id,ParameterView.FromDictionary(new Dictionary<string,object?>{{"Compact",true}}));return c;});
  public Task<ConversationComposer> MountComposer()=>Dispatcher.InvokeAsync(async()=>{var c=(ConversationComposer)InstantiateComponent(typeof(ConversationComposer));composerId=AssignRootComponentId(c);await RenderRootComponentAsync(composerId,ParameterView.FromDictionary(new Dictionary<string,object?>{{"ConversationId",Guid.NewGuid()},{"AgentReady",true}}));return c;});
  public bool TextareaDisabled(){var frames=GetCurrentRenderTreeFrames(composerId);var index=Array.FindIndex(frames.Array,0,frames.Count,f=>f.FrameType==RenderTreeFrameType.Element&&f.ElementName=="textarea");Assert.True(index>=0);for(var i=index+1;i<frames.Count&&frames.Array[i].FrameType==RenderTreeFrameType.Attribute;i++)if(frames.Array[i].AttributeName=="disabled")return Equals(frames.Array[i].AttributeValue,true);return false;}
  protected override Task UpdateDisplayAsync(in RenderBatch batch)=>Task.CompletedTask;
  protected override void HandleException(Exception exception)=>throw new InvalidOperationException("Component rendering failed",exception);
  public new async ValueTask DisposeAsync(){await Dispatcher.InvokeAsync(()=>base.Dispose());await services.DisposeAsync();}
 }
 sealed class Navigation:NavigationManager{public Navigation()=>Initialize("http://localhost/","http://localhost/xiaoyi/test");protected override void NavigateToCore(string uri,bool forceLoad){}protected override void SetNavigationLockState(bool value){}}
 sealed class Js:IJSRuntime{public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(id=="import"?(T)(object)new RenderingAssets.UnsupportedModule():default(T)!);public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);}
 sealed class BrowserFile(string name,string contents,bool blocked=false,byte[]? data=null,bool failOnce=false):IBrowserFile
 {
  readonly byte[] bytes=data??System.Text.Encoding.UTF8.GetBytes(contents);public GateStream Stream{get;private set;}=null!;public int Opens{get;private set;}public string Name=>name;public DateTimeOffset LastModified=>DateTimeOffset.UtcNow;public long Size=>bytes.Length;public string ContentType=>Path.GetExtension(name) switch{".jpg"=>"image/jpeg",".png"=>"image/png",_=>"text/plain"};
  public Stream OpenReadStream(long maximum,CancellationToken token=default){Assert.True(Size<=maximum);Opens++;if(failOnce&&Opens==1)throw new IOException("temporary transfer failure");return Stream=new GateStream(bytes,blocked);}
 }
 sealed class GateStream(byte[] bytes,bool blocked):MemoryStream(bytes,false)
 {
  public TaskCompletionSource Started{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);public TaskCompletionSource Release{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);public bool Cancelled{get;private set;}
  public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default){if(blocked&&Position>0){Started.TrySetResult();try{await Release.Task.WaitAsync(token);}catch(OperationCanceledException){Cancelled=true;throw;}}return await base.ReadAsync(buffer,token);}
 }
}
#pragma warning restore BL0006
