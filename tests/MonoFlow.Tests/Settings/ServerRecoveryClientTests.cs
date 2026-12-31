using System.Text.Json;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;
public sealed class ServerRecoveryClientTests
{
 [Theory]
 [InlineData("control_storage_denied","ReadWritePaths")]
 [InlineData("control_storage_failed","ReadWritePaths")]
 [InlineData("invalid_operation","完整部署配置")]
 [InlineData("control_failed","服务日志")]
 public async Task Scheduled_cleanup_distinguishes_controller_failures(string code,string expected)
 {
  var client=new ServerRecoveryClient("/unused",true,_=>Task.FromResult(JsonSerializer.Serialize(new{error=code})));
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>client.CleanupScheduledAsync([new(Guid.NewGuid(),1)],Guid.NewGuid()));
  Assert.Contains(expected,error.Message);
 }
 [Fact]
 public void Controller_storage_failures_do_not_expose_paths_or_secrets()
 {
  Assert.Equal("control_storage_denied",ServerRecoveryHost.ControlError(new UnauthorizedAccessException("SECRET /private/config")));
  Assert.Equal("control_storage_failed",ServerRecoveryHost.ControlError(new IOException("SECRET /private/config")));
 }
 [Fact]
 public async Task Unsupported_platform_never_calls_the_controller()
 {
  var client=new ServerRecoveryClient(ServerRecoveryClient.DefaultBackupRoot,false,_=>throw new InvalidOperationException());
  Assert.False((await client.StatusAsync()).Available);
  await Assert.ThrowsAsync<RuleViolation>(()=>client.SubmitAsync(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),"/tmp/backup"));
 }
 [Theory]
 [InlineData("/tmp/monoflow-20261021T045026-687517b7")]
 [InlineData("/var/lib/monoflow/backups/../monoflow-20261021T045026-687517b7")]
 [InlineData("/var/lib/monoflow/backups/$(touch bad)")]
 [InlineData("/var/lib/monoflow/backups/monoflow-20261021T045026-687517b7/nested")]
 public void Controller_never_accepts_arbitrary_paths_or_shell_arguments(string bundle)=>Assert.Throws<RuleViolation>(()=>ServerRecoveryClient.BundleName(bundle,ServerRecoveryClient.DefaultBackupRoot));
 [Fact]
 public async Task Submit_serializes_fixed_ids_and_basename_without_command_or_credentials()
 {
  var id=Guid.NewGuid();var backup=Guid.NewGuid();var actor=Guid.NewGuid();string? sent=null;
  var (root,bundle)=ReadyBundle();
  var client=new ServerRecoveryClient(root,true,request=>{sent=request;return Task.FromResult(JsonSerializer.Serialize(new{available=true,job=new{id,backupId=backup,state="queued",createdAt=DateTimeOffset.UtcNow,completedAt=(DateTimeOffset?)null,errorCode=""}}));});
  var status=await client.SubmitAsync(id,backup,actor,bundle);
  Assert.True(status.Job!.IsActive);Assert.Equal(id,status.Job.Id);
  using var json=JsonDocument.Parse(sent!);Assert.Equal(5,json.RootElement.EnumerateObject().Count());
  Assert.Equal("submit",json.RootElement.GetProperty("operation").GetString());
  Assert.Equal("monoflow-20261021T045026-687517b7",json.RootElement.GetProperty("bundle").GetString());
  Assert.Equal(actor,json.RootElement.GetProperty("actorId").GetGuid());Assert.DoesNotContain("/var/",sent);
 }
 [Fact]
 public async Task Lost_status_connection_disables_submission_without_inventing_success()
 {
  var status=await new ServerRecoveryClient(ServerRecoveryClient.DefaultBackupRoot,true,_=>throw new IOException("secret path")).StatusAsync();
  Assert.False(status.Available);Assert.Null(status.Job);Assert.DoesNotContain("secret",status.Message);
 }
 // 一个真实存在、结构完整的备份包；提交前的判定现在要求目录本身可恢复。
 static (string Root,string Bundle) ReadyBundle()
 {
  var root=Path.Combine(Path.GetTempPath(),"monoflow-test-"+Guid.NewGuid().ToString("N"));
  var bundle=Path.Combine(root,"monoflow-20261021T045026-687517b7");
  Directory.CreateDirectory(Path.Combine(bundle,"files"));
  File.WriteAllText(Path.Combine(bundle,"manifest.json"),"{}");
  File.WriteAllText(Path.Combine(bundle,"database.dump"),"");
  AppDomain.CurrentDomain.ProcessExit+=(_,_)=>{try{Directory.Delete(root,true);}catch(IOException){}};
  return(root,bundle);
 }
 [Fact]
 public async Task Controller_error_is_sanitized()
 {
  var client=new ServerRecoveryClient(ReadyBundle().Root,true,_=>Task.FromResult("{\"error\":\"secret connection string\"}"));
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>client.SubmitAsync(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),ReadyBundle().Bundle));
  Assert.DoesNotContain("secret",error.Message);
 }
}
