using System.Text.Json;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed class ServerRecoveryHostTests:IDisposable
{
 readonly DirectoryInfo root=Directory.CreateTempSubdirectory("recovery-control-");
 readonly List<string[]> calls=[];
 string unit="inactive";bool dispatchFails;
 RecoveryStateStore Store=>new(root.FullName);
 ServerRecoveryHost Host=>new(Store,args=>{calls.Add(args);if(args[0]=="start"&&dispatchFails)throw new IOException();return Task.FromResult(unit);},()=>Task.FromResult(true));
 static string Request(Guid id,Guid? backup=null,string? bundle=null)=>JsonSerializer.Serialize(new{operation="submit",id,backupId=backup??Backup,actorId=Actor,bundle=bundle??"monoflow-20261021T045026-687517b7"});
 static readonly Guid Backup=Guid.NewGuid(),Actor=Guid.NewGuid();
 public void Dispose()=>root.Delete(true);
 [Fact]public async Task Duplicate_submission_dispatches_once_and_returns_no_private_job_fields()
 {
  var id=Guid.NewGuid();var first=JsonSerializer.Serialize(await Host.HandleControlAsync(Request(id)));var second=JsonSerializer.Serialize(await Host.HandleControlAsync(Request(id)));
  Assert.Equal(first,second);Assert.Single(calls,c=>c[0]=="start");Assert.DoesNotContain("bundle",first);Assert.DoesNotContain("actorId",first);
  Assert.Equal(id,Store.Current()!.Id);
 }
 [Fact]public async Task Same_key_different_backup_and_second_job_are_rejected()
 {
  var id=Guid.NewGuid();await Host.HandleControlAsync(Request(id));
  Assert.Equal("request_conflict",(await Assert.ThrowsAsync<InvalidDataException>(()=>Host.HandleControlAsync(Request(id,Guid.NewGuid())))).Message);
  Assert.Equal("recovery_busy",(await Assert.ThrowsAsync<InvalidDataException>(()=>Host.HandleControlAsync(Request(Guid.NewGuid())))).Message);
 }
 [Theory][InlineData("../escape")][InlineData("/etc/passwd")][InlineData("monoflow-$(id)")]
 public async Task Arbitrary_paths_are_rejected_before_dispatch(string bundle)
 {await Assert.ThrowsAsync<InvalidDataException>(()=>Host.HandleControlAsync(Request(Guid.NewGuid(),bundle:bundle)));Assert.Null(Store.Current());}
 [Fact]public async Task Extra_commands_and_invalid_ids_are_rejected()
 {
  foreach(var input in new[]{Request(Guid.Empty),Request(Guid.NewGuid()).Replace("\"operation\":", "\"command\":\"id\",\"operation\":")})
   await Assert.ThrowsAsync<InvalidDataException>(()=>Host.HandleControlAsync(input));
  Assert.DoesNotContain(calls,c=>c[0]=="start");
 }
 [Fact]public async Task Maintenance_and_an_exiting_unit_both_block_new_dispatch()
 {
  unit="deactivating";await Assert.ThrowsAsync<InvalidDataException>(()=>Host.HandleControlAsync(Request(Guid.NewGuid())));
  unit="inactive";Store.Maintain(new(Guid.NewGuid(),"failed",new string('a',64),123));
  Assert.Equal("maintenance_active",(await Assert.ThrowsAsync<InvalidDataException>(()=>Host.HandleControlAsync(Request(Guid.NewGuid())))).Message);
 }
 [Fact]public async Task Failed_dispatch_is_durable_and_same_request_never_retries_it()
 {
  dispatchFails=true;var id=Guid.NewGuid();await Host.HandleControlAsync(Request(id));await Host.HandleControlAsync(Request(id));
  Assert.Equal("dispatch_failed",Store.Current()!.ErrorCode);Assert.Single(calls,c=>c[0]=="start");
 }
 [Fact]public async Task Reconciliation_respects_the_cli_worker_lock_and_keeps_maintenance_on_failure()
 {
  var state=new RecoveryMaintenance(Guid.NewGuid(),"restoring",new string('a',64),123);Store.Maintain(state);
  Store.Save(new(state.JobId,Backup,Actor,"bundle","running",DateTimeOffset.UtcNow.AddMinutes(-5)));
  using(Store.Lock("worker")){await Host.HandleControlAsync("{\"operation\":\"status\"}");Assert.Equal("running",Store.Current()!.State);}
  await Host.HandleControlAsync("{\"operation\":\"status\"}");Assert.Equal("interrupted",Store.Current()!.ErrorCode);
  Assert.NotNull(RecoveryStateStore.ReadMaintenance(Store.MaintenancePath));Assert.DoesNotContain(calls,c=>c[0]=="start");
 }
 [Fact]public void Environment_switch_replaces_both_target_keys_and_rejects_listener_changes()
 {
  var before="Urls=http://127.0.0.1:5188\nStorage__Root=/old\nConnectionStrings__MonoFlow=old\nUnrelated=keep\n";
  var after=RecoveryRunner.SetEnvironment(RecoveryRunner.SetEnvironment(before,"Storage__Root","/new files"),"ConnectionStrings__MonoFlow","Host=local;Database=new");
  RecoveryRunner.ValidateListenerUnchanged(before,after);Assert.DoesNotContain("=/old",after);Assert.Contains("Unrelated=keep",after);
  Assert.Contains("Storage__Root=\"/new files\"",after);Assert.Throws<InvalidOperationException>(()=>RecoveryRunner.ValidateListenerUnchanged(before,after.Replace("5188","5199")));
 }
 [Fact]public void Manual_modes_require_explicit_execution_and_keep_parent_directory_selection()
 {
  Assert.False(ServerRecoveryHost.ParseOptions(["--cutover","--bundle",root.FullName]).Yes);
  Assert.Throws<InvalidDataException>(()=>ServerRecoveryHost.ParseOptions(["--drill","--with-config"]));
  foreach(var name in new[]{"monoflow-20261021T000000-11111111","monoflow-20261022T000000-22222222"})
  {var path=Path.Combine(root.FullName,name);Directory.CreateDirectory(path);File.WriteAllText(Path.Combine(path,"manifest.json"),"{}");}
  Assert.EndsWith("22222222",ServerRecoveryHost.ResolveBundle(root.FullName,root.FullName));
 }
}
