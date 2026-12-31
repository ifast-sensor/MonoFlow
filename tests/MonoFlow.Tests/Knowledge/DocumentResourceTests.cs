using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using MonoFlow.Web.Components.Pages.Settings;
using Xunit;
namespace MonoFlow.Tests;

public sealed class DocumentResourceTests
{
 static DocumentResourceHardware Machine(int cores,int gib)=>new(cores,gib*1073741824L);
 [Theory]
 [InlineData(2,4,1,1)][InlineData(4,8,1,2)][InlineData(8,16,2,2)]
 [InlineData(16,4,1,1)][InlineData(2,32,1,1)][InlineData(8,8,1,2)]
 public void Recommendations_follow_both_cpu_and_memory(int cores,int gib,int processes,int threads)
 {
  var result=DocumentResourcePolicy.Recommend(Machine(cores,gib));result.Validate();
  Assert.Equal(processes,result.PdfProcesses);Assert.Equal(threads,result.EmbeddingThreads);Assert.Equal(1,result.OcrThreads);Assert.Equal(50,result.BackgroundPercent);
 }
 [Theory]
 [InlineData(0,1,1,50)][InlineData(5,1,1,50)][InlineData(1,0,1,50)][InlineData(1,5,1,50)]
 [InlineData(1,1,0,50)][InlineData(1,1,9,50)][InlineData(1,1,1,19)][InlineData(1,1,1,101)]
 public void Invalid_limits_are_rejected(int pdf,int ocr,int embedding,int percent)=>Assert.Throws<RuleViolation>(()=>new DocumentResourcePolicy(pdf,ocr,embedding,percent).Validate());
 [Fact]
 public void Downsizing_clamps_effective_limits_without_rewriting_saved_values()
 {
  var saved=new DocumentResourcePolicy(4,4,8,70,7);var runtime=new DocumentResourceRuntime(saved,Machine(2,4));
  Assert.Equal(saved,runtime.Configured);Assert.Equal(new(2,2,2,70,7),runtime.Effective);
  Assert.True(saved.SameValues(saved with{Revision=8}));Assert.False(saved.SameValues(runtime.Effective));
 }
 [Fact]
 public async Task Pdf_slots_are_shared_cancelable_and_released_once()
 {
  var runtime=new DocumentResourceRuntime(new(1),Machine(4,8));var first=await runtime.EnterPdfAsync(default);
  using var cancel=new CancellationTokenSource();var waiting=runtime.EnterPdfAsync(cancel.Token);Assert.False(waiting.IsCompleted);
  cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>waiting);
  first.Dispose();first.Dispose();using var next=await runtime.EnterPdfAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
  using var cancelSecond=new CancellationTokenSource();var blocked=runtime.EnterPdfAsync(cancelSecond.Token);Assert.False(blocked.IsCompleted);cancelSecond.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>blocked);
 }
 [Fact]
 public async Task Pdf_queue_has_a_bound_and_cancellation_frees_waiting_capacity()
 {
  var runtime=new DocumentResourceRuntime(new(1),Machine(4,8));var active=await runtime.EnterPdfAsync(default);
  using var cancel=new CancellationTokenSource();var queued=Enumerable.Range(0,32).Select(_=>{using var user=DocumentWorkContext.Use(Guid.NewGuid(),Guid.NewGuid());return runtime.EnterPdfAsync(cancel.Token);}).ToArray();
  await Assert.ThrowsAsync<RuleViolation>(()=>runtime.EnterPdfAsync(default));cancel.Cancel();
  foreach(var task in queued)await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);
  active.Dispose();using var next=await runtime.EnterPdfAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
 }
 [Fact]
 public async Task Background_conversation_and_page_rendering_all_wait_before_starting_a_process()
 {
  var runtime=new DocumentResourceRuntime(new(1),Machine(4,8));using var active=await runtime.EnterPdfAsync(default);
  var extractor=new IsolatedKnowledgePdfExtractor("/never-start-this-executable",resources:runtime);
  var bytes=File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","knowledge-mixed.pdf"));
  using var cancel=new CancellationTokenSource();
  Task[] tasks=[extractor.ExtractSliceAsync("test.pdf",bytes,1,_=>{},cancel.Token),extractor.ExtractConversationSliceAsync("test.pdf",bytes,1,_=>{},cancel.Token),extractor.RenderAsync("test.pdf",bytes,1,cancel.Token)];
  Assert.All(tasks,task=>Assert.False(task.IsCompleted));cancel.Cancel();
  foreach(var task in tasks)await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);
 }
 [Theory][InlineData(20,4000)][InlineData(50,1000)][InlineData(100,0)]
 public void Background_percentage_means_duty_cycle_not_server_cpu(int percent,int restMs)=>Assert.Equal(TimeSpan.FromMilliseconds(restMs),EmbeddingWorkGate.RestDuration(TimeSpan.FromSeconds(1),percent));
 [Fact]public void A_slow_inference_does_not_create_a_rest_longer_than_the_job_lease()=>Assert.Equal(TimeSpan.FromSeconds(30),EmbeddingWorkGate.RestDuration(TimeSpan.FromMinutes(2),20));
 sealed class Clock:TimeProvider
 {
  long ticks;public override long TimestampFrequency=>TimeSpan.TicksPerSecond;public override long GetTimestamp()=>Interlocked.Read(ref ticks);
  public void Advance(TimeSpan duration)=>Interlocked.Add(ref ticks,duration.Ticks);
 }
 [Fact]
 public async Task Query_bypasses_shared_background_cooldown_and_waiting_passage_can_cancel()
 {
  var clock=new Clock();var gate=new EmbeddingWorkGate(50,clock);
  using(await gate.EnterAsync(false)){clock.Advance(TimeSpan.FromSeconds(10));}
  using var cancel=new CancellationTokenSource();var passage=gate.EnterAsync(false,cancel.Token);Assert.False(passage.IsCompleted);
  using(await gate.EnterAsync(true).WaitAsync(TimeSpan.FromSeconds(2))){}
  Assert.False(passage.IsCompleted);cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>passage);
  clock.Advance(TimeSpan.FromSeconds(10));using var resumed=await gate.EnterAsync(false).WaitAsync(TimeSpan.FromSeconds(2));
 }
 [Fact]
 public async Task Waiting_queries_run_before_background_even_when_background_queued_first()
 {
  var gate=new EmbeddingWorkGate(100);var active=await gate.EnterAsync(false);
  var background=gate.EnterAsync(false);var query=gate.EnterAsync(true);active.Dispose();
  using(await query.WaitAsync(TimeSpan.FromSeconds(2))){Assert.False(background.IsCompleted);}
  using var resumed=await background.WaitAsync(TimeSpan.FromSeconds(2));
 }
 [Theory][InlineData("system.info")][InlineData("system.model")][InlineData("business.setting")]
 public async Task Only_system_setting_permission_can_read_or_save(string permission)
 {
  var f=new Fixture(permission);
  Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>f.Service.GetAsync(Machine(4,8)))).Code);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Service.SaveAsync(new(),Guid.NewGuid()));Assert.Equal(0,f.Reads);Assert.Equal(0,f.Writes);
 }
 [Fact]
 public async Task Global_limits_cannot_be_overridden_from_another_company_or_multi_company_installation()
 {
  var f=new Fixture();f.Installation=null;
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Service.GetAsync(Machine(4,8)));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Service.SaveAsync(new(),Guid.NewGuid()));Assert.Equal(0,f.Writes);
 }
 [Fact]
 public async Task Settings_roundtrip_revision_conflicts_and_restart_boundary()
 {
  var f=new Fixture();var machine=Machine(4,8);var initial=await f.Service.GetAsync(machine);
  Assert.Equal(DocumentResourcePolicy.Recommend(machine),initial);
  var runtime=new DocumentResourceRuntime(initial,machine);var requested=initial with{BackgroundPercent=30};
  await f.Service.SaveAsync(requested,Guid.NewGuid());var saved=await f.Service.GetAsync(machine);
  Assert.Equal(1,saved.Revision);Assert.Equal(30,saved.BackgroundPercent);Assert.False(saved.SameValues(runtime.Configured));
  var afterRestart=new DocumentResourceRuntime(await DocumentResourceSettingsService.ReadAsync(f.Db,f.Actor.CompanyId,machine),machine);
  Assert.Equal(30,afterRestart.Effective.BackgroundPercent);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Service.SaveAsync(requested,Guid.NewGuid()));Assert.Equal(1,f.Writes);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Service.SaveAsync(saved with{PdfProcesses=5},Guid.NewGuid()));Assert.Equal(1,f.Writes);
 }
 [Fact]
 public async Task Malformed_stored_configuration_does_not_silently_raise_limits()
 {
  var f=new Fixture();f.Row=new(){Payload="{\"PdfProcesses\":99}",Revision=1};
  await Assert.ThrowsAsync<RuleViolation>(()=>DocumentResourceSettingsService.ReadAsync(f.Db,f.Actor.CompanyId,Machine(4,8)));
 }
 [Fact]
 public async Task Settings_page_explains_hardware_recommendations_and_pending_restart()
 {
  var f=new Fixture();await f.Service.SaveAsync(new(1,1,1,30),Guid.NewGuid());
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(new OperationNotices()).AddSingleton<IJSRuntime>(new Js())
   .AddSingleton(new WorkspaceService(new Current(f.Actor.Id),new Unit(f.Db))).AddSingleton(new SystemOperationsService(new Current(f.Actor.Id),new Unit(f.Db))).AddSingleton<NavigationManager>(new Navigation()).AddSingleton(f.Service).AddSingleton<IDocumentResourceRuntime>(new DocumentResourceRuntime(new(),Machine(2,4))).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var html=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<DocumentProcessing>()).ToHtmlString()));
  Assert.Contains("2 个逻辑 CPU",html);Assert.Contains("4.0 GiB",html);Assert.Contains("已保存，待重启生效",html);
  Assert.Contains("填入本机建议值",html);Assert.Contains("不是 CPU 使用率上限",html);Assert.Contains("4 核 / 8 GiB",html);
 }
 sealed class Navigation:NavigationManager{public Navigation()=>Initialize("http://localhost/","http://localhost/system/document-processing");}
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
 }
 sealed class Current(Guid id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(id);}
 sealed class Unit(IWorkspace db):IUnitOfWork
 {
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);
 }
 sealed class Fixture
 {
  public Actor Actor;public Guid? Installation;public StoredSetting? Row;public IWorkspace Db;public DocumentResourceSettingsService Service;public int Reads,Writes;
  public Fixture(string permission="system.setting")
  {
   Actor=new(Guid.NewGuid(),Guid.NewGuid(),"operator",true,[new(permission,DataScope.All)]);Installation=Actor.CompanyId;
   Db=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
   ((AgentOptionalReadToolTests.ReadWorkspace)Db).Read=(name,args)=>name switch
   {
    "ActorAsync"=>Task.FromResult(Actor),"InstallationCompanyAsync"=>Task.FromResult(Installation),
    "UserCompanyAsync"=>Task.FromResult<Guid?>(Actor.CompanyId),
    "LockSalesAsync" or "RecordBusinessRejectionAsync" or "RecordSalesResultAsync"=>Task.CompletedTask,
    "SalesResultAsync"=>Task.FromResult<Guid?>(null),"DocumentResourceSettingAsync"=>Read(args),"SaveSettingAsync"=>Save(args),
    _=>throw new InvalidOperationException(name)
   };
   Service=new(new Current(Actor.Id),new Unit(Db));
  }
  Task<StoredSetting?> Read(object?[] args){Assert.Equal(Actor.CompanyId,args[0]);Reads++;return Task.FromResult(Row);}
  Task Save(object?[] args)
  {
   Assert.Equal(Actor,args[0]);Assert.Equal(DocumentResourceSettingsService.Key,args[1]);
   if((long)args[3]! !=(Row?.Revision??0))throw new RuleViolation("version conflict");
   Row=new(){Key=(string)args[1]!,Payload=(string)args[2]!,Revision=(Row?.Revision??0)+1};Writes++;return Task.CompletedTask;
  }
 }
}
