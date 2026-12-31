using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Web;
using MonoFlow.Web.Components.Pages.Settings;
using System.Reflection;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class SystemMonitoringTests
{
 static Actor User(params string[] permissions)=>new(Guid.NewGuid(),Guid.NewGuid(),"operator",true,permissions.Select(p=>new Grant(p,DataScope.All)).ToArray());
 sealed class Current(Guid id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(id);}
 sealed class Unit(IWorkspace workspace):IUnitOfWork
 {
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>action(workspace);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>action(workspace);
 }
 sealed class Probe:ISystemRuntimeProbe
 {
  public int Reads;
  public RuntimeSnapshot Get(){Reads++;return new(DateTimeOffset.UtcNow,"1",TimeSpan.Zero,2,null,10,5,100,true,100,200,new(),new(1,0,0,0,null),new(1,0,0,0,null),null);}
  public Task<StorageScan> StorageAsync(){Reads++;return Task.FromResult(new StorageScan(DateTimeOffset.UtcNow,12,34,true));}
 }
 sealed class Cleanup:IFileCleanupBackend
 {
  public int Reads,Writes;
  public Task<FileCleanupPreview> EstimateAsync(Actor actor){Reads++;return Task.FromResult(new FileCleanupPreview(Guid.NewGuid(),DateTimeOffset.UtcNow.AddMinutes(15),2,10));}
  public Task<FileCleanupResult> ExecuteAsync(Actor actor,Guid id){Writes++;return Task.FromResult(new FileCleanupResult(1,0));}
 }
 sealed class Fixture
 {
  public Actor Actor;public IWorkspace Workspace;public IUnitOfWork Database;public ICurrentUser Current;public int Queries;public List<string> Audits=[];
  public Fixture(params string[] grants)
  {
   Actor=User(grants);Workspace=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
   ((AgentOptionalReadToolTests.ReadWorkspace)Workspace).Read=(name,args)=>name switch
   {
    "ActorAsync"=>Task.FromResult(Actor),
    "UserCompanyAsync"=>Task.FromResult<Guid?>(Actor.CompanyId),
    "LockSalesAsync" or "RecordBusinessRejectionAsync"=>Task.CompletedTask,
    "SystemHealthAsync"=>Query(new SystemHealth{VectorQueued=7,SampledAt=DateTimeOffset.UtcNow}),
    "StorageUsageAsync"=>Query(new StorageUsage{RegisteredFiles=3,DatabaseBytes=123}),
    "BackupHealthAsync"=>Query(new BackupHealth{Failed=2}),
    "KnowledgeEmbeddingStatusAsync"=>Query(new KnowledgeEmbeddingStatus{Total=5,Ready=3}),
    "TaskHealthAsync"=>Query<IReadOnlyList<TaskHealthRow>>([new(){Kind="index",ErrorCode="/private/data/customer-secret.docx"},new(){Kind="vector",ErrorCode="lease_expired"}]),
    "RecordMaintenanceAsync"=>Audit(args),
    _=>throw new InvalidOperationException(name) // in particular, no company-installation gate on global monitoring
   };
   Database=new Unit(Workspace);Current=new Current(Actor.Id);
  }
  Task<T> Query<T>(T value){Queries++;return Task.FromResult(value);}
  Task Audit(object?[] args){Audits.Add((string)args[2]!);return Task.CompletedTask;}
 }
 [Fact]public async Task Unauthorized_readers_do_not_probe_database_storage_or_process()
 {
  var f=new Fixture("system.setting");var probe=new Probe();var service=new SystemOperationsService(f.Current,f.Database,probe);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.OverviewAsync());await Assert.ThrowsAsync<RuleViolation>(()=>service.StorageAsync());await Assert.ThrowsAsync<RuleViolation>(()=>service.TasksAsync());
  Assert.Equal(0,probe.Reads);Assert.Equal(0,f.Queries);
 }
 [Fact]public async Task Authorized_readers_get_global_snapshots_without_a_company_gate()
 {
  var f=new Fixture("system.info");var probe=new Probe();var service=new SystemOperationsService(f.Current,f.Database,probe);
  var overview=await service.OverviewAsync();Assert.Equal(7,overview.Tasks.VectorQueued);Assert.NotNull(overview.Runtime);
  var storage=await service.StorageAsync();Assert.Equal(123,storage.Usage.DatabaseBytes);Assert.Equal(34,storage.Instance!.BackupBytes);Assert.Equal(2,probe.Reads);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.BackupAsync());await Assert.ThrowsAsync<RuleViolation>(()=>service.SearchAsync());
 }
 [Fact]public async Task Customer_with_misassigned_grants_cannot_read_global_operations()
 {
  var f=new Fixture("system.info","system.backup","system.model");f.Actor=f.Actor with{CustomerId=Guid.NewGuid()};var service=new SystemOperationsService(f.Current,f.Database);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.GetAsync());await Assert.ThrowsAsync<RuleViolation>(()=>service.BackupAsync());await Assert.ThrowsAsync<RuleViolation>(()=>service.SearchAsync());Assert.Equal(0,f.Queries);
 }
 [Fact]public async Task Task_summary_exposes_codes_not_exception_paths()
 {
  var f=new Fixture("system.info");var rows=await new SystemOperationsService(f.Current,f.Database).TasksAsync();
  Assert.Equal("processing_failed",rows[0].ErrorCode);Assert.Equal("lease_expired",rows[1].ErrorCode);
 }
 [Theory][InlineData("system.info")][InlineData("system.maintenance")]
 public async Task File_cleanup_requires_both_view_and_maintenance_permissions(string permission)
 {
  var f=new Fixture(permission);var backend=new Cleanup();var service=new FileMaintenanceService(f.Current,f.Database,backend);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.EstimateAsync());await Assert.ThrowsAsync<RuleViolation>(()=>service.ExecuteAsync(Guid.NewGuid()));Assert.Equal(0,backend.Reads);Assert.Equal(0,backend.Writes);
 }
 [Fact]public async Task Maintenance_is_audited_and_permission_is_rechecked_after_preview()
 {
  var f=new Fixture("system.info","system.maintenance");var backend=new Cleanup();var service=new FileMaintenanceService(f.Current,f.Database,backend);
  var preview=await service.EstimateAsync();Assert.Equal("maintenance.files.estimate",Assert.Single(f.Audits));
  f.Actor=f.Actor with{Grants=[]};await Assert.ThrowsAsync<RuleViolation>(()=>service.ExecuteAsync(preview.Id));Assert.Equal(0,backend.Writes);
 }
 [Fact]public async Task Maintenance_records_execution_outcome()
 {
  var f=new Fixture("system.info","system.maintenance");var backend=new Cleanup();var service=new FileMaintenanceService(f.Current,f.Database,backend);
  var result=await service.ExecuteAsync(Guid.NewGuid());Assert.Equal(1,result.Removed);Assert.Equal(new[]{"maintenance.files.start","maintenance.files.finish"},f.Audits);
 }
 [Fact]public async Task Queue_snapshot_tracks_waiting_users_and_cancellation_without_exposing_identities()
 {
  var gate=new UserFairWorkGate(1);var user=new DocumentWorkUser(Guid.NewGuid(),Guid.NewGuid());using var running=await gate.EnterAsync(user);using var cancel=new CancellationTokenSource();
  var first=gate.EnterAsync(user,cancel.Token);var second=gate.EnterAsync(user,cancel.Token);var third=gate.EnterAsync(new(Guid.NewGuid(),Guid.NewGuid()),cancel.Token);
  var snapshot=gate.Snapshot();Assert.Equal(1,snapshot.Running);Assert.Equal(3,snapshot.Waiting);Assert.Equal(2,snapshot.WaitingUsers);Assert.NotNull(snapshot.OldestWaitingAt);Assert.DoesNotContain(user.UserId.ToString(),JsonSerializer.Serialize(snapshot));
  cancel.Cancel();foreach(var task in new[]{first,second,third})await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);Assert.Equal(0,gate.Snapshot().Waiting);Assert.Null(gate.Snapshot().OldestWaitingAt);
 }
 [Fact]public void Cleanup_excludes_referenced_recent_unknown_and_symlink_files()
 {
  var dir=Path.Combine(Path.GetTempPath(),"monoflow-cleanup-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
  try
  {
   var id=Guid.NewGuid();var path=Path.Combine(dir,id.ToString("N")+".bin");File.WriteAllText(path,"original");File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddDays(-2));var cutoff=DateTime.UtcNow.AddDays(-1);
   Assert.True(FileCleanupService.IsCandidate(path,cutoff,new HashSet<Guid>(),out _));Assert.False(FileCleanupService.IsCandidate(path,cutoff,new HashSet<Guid>{id},out _));
   var other=Path.Combine(dir,Guid.NewGuid().ToString("N")+".extra.bin");File.Copy(path,other);File.SetLastWriteTimeUtc(other,DateTime.UtcNow.AddDays(-2));Assert.False(FileCleanupService.IsCandidate(other,cutoff,new HashSet<Guid>(),out _));
   var link=Path.Combine(dir,Guid.NewGuid().ToString("N")+".bin");File.CreateSymbolicLink(link,path);Assert.False(FileCleanupService.IsCandidate(link,cutoff,new HashSet<Guid>(),out _));
   File.SetLastWriteTimeUtc(path,DateTime.UtcNow);Assert.False(FileCleanupService.IsCandidate(path,cutoff,new HashSet<Guid>(),out _));
  }finally{Directory.Delete(dir,true);}
 }
 [Fact]public void Disk_measure_does_not_follow_links_or_count_their_targets_twice()
 {
  var dir=Path.Combine(Path.GetTempPath(),"monoflow-measure-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
  try{var file=Path.Combine(dir,"one");File.WriteAllBytes(file,[1,2,3]);File.CreateSymbolicLink(Path.Combine(dir,"link"),file);var snapshot=SystemRuntimeProbe.Measure(dir);Assert.True(snapshot.Complete);Assert.Equal(3,snapshot.Bytes);}finally{Directory.Delete(dir,true);}
 }
 [Fact]public void System_tools_are_read_only_permission_gated_and_excluded_from_groups()
 {
  var a=User("system.info","system.backup");var names=new[]{"get_system_status","get_storage_usage","get_backup_status"};
  foreach(var name in names){var t=Assert.Single(AgentService.AvailableTools(a),t=>t.Name==name);Assert.Equal(AgentToolEffect.Read,t.Effect);Assert.True(t.InternalAudience);Assert.Empty(t.Schema.GetProperty("properties").EnumerateObject());}
  Assert.DoesNotContain(AgentService.AvailableTools(User()),t=>names.Contains(t.Name));Assert.DoesNotContain(AgentService.AvailableTools(a with{CustomerId=Guid.NewGuid()}),t=>names.Contains(t.Name));
  var method=typeof(AgentService).GetMethod("GroupTools",BindingFlags.Static|BindingFlags.NonPublic)!;var group=(IReadOnlyList<AgentTool>)method.Invoke(null,[a,a,new[]{a},false,false])!;Assert.DoesNotContain(group,t=>names.Contains(t.Name));
 }
 sealed class Navigation:NavigationManager{public Navigation()=>Initialize("http://localhost/","http://localhost/system");}
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string name,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string name,CancellationToken token,object?[]? args)=>InvokeAsync<T>(name,args);
 }
 [Fact]public async Task Overview_renders_measured_state_and_storage_reader_cannot_see_cleanup_controls()
 {
  var f=new Fixture("system.info");var probe=new Probe();using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(new OperationNotices()).AddSingleton<IJSRuntime>(new Js()).AddSingleton<NavigationManager>(new Navigation())
   .AddSingleton(new WorkspaceService(f.Current,f.Database)).AddSingleton(new SystemOperationsService(f.Current,f.Database,probe)).AddSingleton<IFileMaintenance>(new FileMaintenanceService(f.Current,f.Database,new Cleanup())).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var overview=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<SystemInfo>()).ToHtmlString()));
  Assert.Contains("整实例的运行状态",overview);Assert.Contains("进程 CPU",overview);Assert.Contains("文件存储读写",overview);Assert.DoesNotContain("首版开发",overview);
  var storage=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<SystemOperations>()).ToHtmlString()));
  Assert.Contains("存储占用",storage);Assert.DoesNotContain("无引用文件清理",storage);Assert.DoesNotContain("执行清理",storage);
 }
 [Theory][InlineData("owner")][InlineData("company")][InlineData("expired")]
 public async Task Cleanup_tickets_reject_other_actors_and_expiration_before_accessing_database(string change)
 {
  await using var database=new Database("Host=localhost;Database=not_used;Username=not_used");var cleanup=new FileCleanupService(database);var owner=User("system.info","system.maintenance");var caller=change switch{"owner"=>owner with{Id=Guid.NewGuid()},"company"=>owner with{CompanyId=Guid.NewGuid()},_=>owner};
  var ticketType=typeof(FileCleanupService).GetNestedType("Ticket",BindingFlags.NonPublic)!;
  var ticket=Activator.CreateInstance(ticketType,owner,DateTimeOffset.UtcNow.AddMinutes(change=="expired"?-1:1),Array.Empty<FileCleanupService.Candidate>())!;
  var tickets=(System.Collections.IDictionary)typeof(FileCleanupService).GetField("tickets",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(cleanup)!;var id=Guid.NewGuid();tickets.Add(id,ticket);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>cleanup.ExecuteAsync(caller,id));Assert.Contains("预估",error.Message);Assert.True(tickets.Contains(id));
 }

}
