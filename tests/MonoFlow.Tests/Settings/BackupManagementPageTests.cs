using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Pages.Settings;
using Xunit;

namespace MonoFlow.Tests;

public sealed class BackupManagementPageTests
{
 [Theory][InlineData(false,true,null)][InlineData(true,true,null)][InlineData(true,false,null)][InlineData(true,true,"running")][InlineData(true,true,"failed")][InlineData(false,true,"succeeded")]
 public async Task Page_exposes_confirmed_recovery_and_manual_fallback(bool expanded,bool available,string? taskState)
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"admin",true,[new("system.backup",DataScope.All)]);
  var workspace=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
  ((AgentOptionalReadToolTests.ReadWorkspace)workspace).Read=(name,_)=>name switch{
   "ActorAsync"=>Task.FromResult(actor),"BackupHealthAsync"=>Task.FromResult(new BackupHealth{LastSuccessAt=DateTimeOffset.Now}),_=>throw new InvalidOperationException(name)};
  var user=new Current(actor.Id);var unit=new Unit(workspace);var backups=new Backups(available,taskState);var js=new Js();var notifications=new LanguageNotifications();
  using var text=new UiText(null!,null!,notifications,js,NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(new OperationNotices()).AddSingleton<IJSRuntime>(js).AddSingleton<NavigationManager>(new Navigation())
   .AddSingleton(new WorkspaceService(user,unit)).AddSingleton(new SystemOperationsService(user,unit)).AddSingleton<IBackupManagementService>(backups).AddSingleton<ISqlMaintenanceService>(new SqlFix()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var html=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync(expanded?typeof(ExpandedBackup):typeof(BackupManagement),ParameterView.Empty)).ToHtmlString()));
  Assert.Contains("/var/lib/monoflow/backups",html);Assert.Contains("文件保存在应用服务器",html);Assert.Contains("备份已生成",html);Assert.Contains("勾选维护窗口",html);Assert.DoesNotContain("全选当前页",html);Assert.DoesNotContain("list-checkbox",html);Assert.DoesNotContain("清理所选",html);Assert.DoesNotContain("清理检查",html);Assert.Contains("备份清理由运维人员在服务器上处理",html);
  Assert.Contains("定时完整备份",html);Assert.Contains("手动备份",html);Assert.Contains("创建手动备份",html);Assert.Contains("不用于判断服务器定时备份",html);Assert.DoesNotContain("最近成功备份已超过 24 小时",html);
  if(available){Assert.Contains("最近定时任务失败",html);Assert.Contains("monoflow-20261030T190000-12345678",html);Assert.Contains("/srv/monoflow/backups/scheduled",html);}else Assert.Contains("定时备份状态暂不可用",html);
  Assert.DoesNotContain("验证隔离恢复",html);Assert.DoesNotContain("Backup:RestoreAdminConnection",html);
  if(expanded){Assert.Contains("55",html);Assert.Contains("database.dump",html);Assert.DoesNotContain("--yes",html);Assert.Contains("备份时间之后的改动不会保留",html);if(BackupRecoveryHelp.Current(Backups.Bundle,available).CanUsePage){Assert.Contains("确认恢复到此备份",html);Assert.Contains("recovery-confirmation",html);}else Assert.DoesNotContain("确认恢复到此备份",html);if(OperatingSystem.IsMacOS()){Assert.Contains("macOS 开发环境",html);Assert.DoesNotContain("复制校验命令",html);Assert.DoesNotContain("restore-linux.sh",html);}Assert.Equal(1,backups.DetailReads);}
  else Assert.Equal(0,backups.DetailReads);
  if(taskState is not null)Assert.Contains("最近恢复任务",html);
  if(taskState=="running")Assert.Contains("不要重复提交",html);
  if(taskState=="failed")Assert.Contains("请保持维护状态",html);
  if(taskState=="succeeded")Assert.Contains("已通过就绪检查",html);
 }
 [Theory][InlineData(true)][InlineData(false)]
 public async Task Sql_maintenance_panel_is_visible_only_when_allowed(bool allowed)
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"admin",true,[new("system.backup",DataScope.All)]);
  var workspace=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();
  ((AgentOptionalReadToolTests.ReadWorkspace)workspace).Read=(name,_)=>name switch{
   "ActorAsync"=>Task.FromResult(actor),"BackupHealthAsync"=>Task.FromResult(new BackupHealth{LastSuccessAt=DateTimeOffset.Now}),_=>throw new InvalidOperationException(name)};
  var user=new Current(actor.Id);var unit=new Unit(workspace);var backups=new Backups();var js=new Js();var notifications=new LanguageNotifications();
  using var text=new UiText(null!,null!,notifications,js,NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(new OperationNotices()).AddSingleton<IJSRuntime>(js).AddSingleton<NavigationManager>(new Navigation())
   .AddSingleton(new WorkspaceService(user,unit)).AddSingleton(new SystemOperationsService(user,unit)).AddSingleton<IBackupManagementService>(backups).AddSingleton<ISqlMaintenanceService>(new SqlFix(allowed)).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var html=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<BackupManagement>(ParameterView.Empty)).ToHtmlString()));
  Assert.Equal(allowed,html.Contains("紧急维护（危险）"));
 }
 public sealed class ExpandedBackup:BackupManagement
 {
  protected override async Task OnInitializedAsync(){await base.OnInitializedAsync();await (Task)typeof(BackupManagement).GetMethod("ShowDetails",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(this,[Backups.Id])!;}
 }
 sealed class SqlFix(bool allowed=false):ISqlMaintenanceService
 {
  public Task<bool> AllowedAsync()=>Task.FromResult(allowed);
  public Task<SqlMaintenancePreview> PreviewAsync(string sql)=>throw new InvalidOperationException("Render must not preview SQL");
  public Task<SqlMaintenanceRun> ExecuteAsync(Guid previewId,Guid backupId,string confirmation)=>throw new InvalidOperationException("Render must not execute SQL");
  public Task<IReadOnlyList<SqlMaintenanceRun>> HistoryAsync(int limit=20)=>Task.FromResult<IReadOnlyList<SqlMaintenanceRun>>([]);
 }
 sealed class Current(Guid id):ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(id);}
 sealed class Unit(IWorkspace db):IUnitOfWork{public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>throw new InvalidOperationException("Read-only render");}
 sealed class Navigation:NavigationManager{public Navigation()=>Initialize("http://localhost/","http://localhost/system/backups");}
 sealed class Js:IJSRuntime{public ValueTask<T> InvokeAsync<T>(string name,object?[]? args)=>ValueTask.FromResult(default(T)!);public ValueTask<T> InvokeAsync<T>(string name,CancellationToken token,object?[]? args)=>InvokeAsync<T>(name,args);}
 sealed class Backups(bool available=true,string? taskState=null):IBackupManagementService
 {
  public static readonly Guid Id=Guid.NewGuid();public const string Bundle="/var/lib/monoflow/backups/monoflow-20261021T045026-687517b7";public int DetailReads;
  public Task<ScheduledBackupStatus> ScheduledStatusAsync()=>Task.FromResult(available?new ScheduledBackupStatus(true,""){Installed=true,Enabled=true,TimerActive=true,LastAttemptAt=DateTimeOffset.UtcNow,Result="exit-code",ExitCode=1,Directory="/srv/monoflow/backups/scheduled",RetentionDays=14,Records=[new("monoflow-20261030T190000-12345678",DateTimeOffset.UtcNow)]}:new ScheduledBackupStatus(false,"定时备份状态暂不可用，请检查服务器控制服务是否已升级。"));
  public Task<ServerRecoveryStatus> RecoveryStatusAsync()=>Task.FromResult(new ServerRecoveryStatus(available,available?"页面恢复已就绪":"当前环境未配置页面恢复，请使用服务器恢复说明。",taskState is null?null:new(Guid.NewGuid(),Id,taskState,DateTimeOffset.Now,null,"")));
  public Task<ServerRecoveryStatus> SubmitRecoveryAsync(Guid backup,Guid key,string confirmation)=>throw new InvalidOperationException("Rendering must not submit recovery");
  public Task<BackupStorageInfo> StorageAsync()=>Task.FromResult(new BackupStorageInfo("/var/lib/monoflow/backups"));
  public Task<BackupDetails> DetailsAsync(Guid id){DetailReads++;return Task.FromResult(new BackupDetails(id,Bundle,3367369,55,""));}
  public Task<IReadOnlyList<BackupSet>> ListAsync()=>Task.FromResult<IReadOnlyList<BackupSet>>([new(){Id=Id,State="ready",CreatedAt=DateTimeOffset.Now}]);
  public Task<IReadOnlyList<RestoreDrill>> DrillsAsync()=>Task.FromResult<IReadOnlyList<RestoreDrill>>([]);
  public Task<IReadOnlyList<DeletePreview>> PreviewCleanupAsync(IReadOnlyList<DeleteItem> items)=>throw new InvalidOperationException("Render must not prepare cleanup");
  public Task<int> CleanupAsync(IReadOnlyList<DeleteItem> items,IReadOnlyDictionary<Guid,string> actions)=>throw new InvalidOperationException("Render must not clean records");
  public Task<RestoreReadiness> RestoreStatusAsync()=>throw new InvalidOperationException("Must not probe administrator credentials");
  public Task<Guid> CreateAsync(Guid key)=>throw new InvalidOperationException("Must not create a backup while rendering");
  public Task<Guid> VerifyRestoreAsync(Guid backup,Guid key)=>throw new InvalidOperationException("Must not restore online");
 }
}
