using System.Text.Json;
using Microsoft.Extensions.Configuration;
using MonoFlow.Application;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed class ScheduledBackupTests
{
 [Theory][InlineData("enabled","active","failed",true,false)][InlineData("disabled","inactive","inactive",false,false)][InlineData("enabled","active","activating",true,true)]
 public async Task Probe_reports_real_timer_and_failure_without_treating_local_bundle_as_success(string enabled,string timerState,string taskState,bool expectedEnabled,bool running)
 {
  var root=Directory.CreateTempSubdirectory("scheduled-backup-test-");
  try
  {
   var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Deployment:Root",root.FullName},{"Backup:RetentionDays","21"},{"Backup:MirrorDirectory","/private-mirror"}}).Build();
   var paths=new LinuxInstallationPaths(config);Directory.CreateDirectory(paths.ScheduledBackups);
   for(var i=1;i<=10;i++)
   {
    var bundle=Directory.CreateDirectory(Path.Combine(paths.ScheduledBackups,$"monoflow-202610{i:00}T190000-12345678"));
    File.WriteAllText(Path.Combine(bundle.FullName,".complete"),"");
    File.WriteAllText(Path.Combine(bundle.FullName,"monoflow.env"),"NEVER_RETURN_SECRET");
   }
   Directory.CreateDirectory(Path.Combine(paths.ScheduledBackups,"monoflow-20261031T190000-12345678")); // Incomplete newest set is not success evidence.
   var calls=new List<string[]>();
   var monitor=new ScheduledBackupMonitor(paths,config,args=>{
    calls.Add(args);Assert.Equal("show",args[0]);
    return Task.FromResult(args[1].EndsWith(".timer")?$"LoadState=loaded\nUnitFileState={enabled}\nActiveState={timerState}\nTimersCalendar={{ OnCalendar=*-*-* 03:00:00 Asia/Shanghai ; next_elapse=unused }}\nNextElapseUSecRealtime=Sat 2026-10-31 19:00:00 UTC":$"LoadState=loaded\nActiveState={taskState}\nResult=exit-code\nExecMainStatus=1\nExecMainStartTimestamp=Fri 2026-10-30 19:03:00 UTC");
   });
   var status=await monitor.ReadAsync();
   Assert.True(status.Available);Assert.True(status.Installed);Assert.Equal(expectedEnabled,status.Enabled);Assert.Equal(running,status.Running);Assert.Equal(timerState=="active",status.TimerActive);
   Assert.Equal("exit-code",status.Result);Assert.Equal(1,status.ExitCode);Assert.Equal(21,status.RetentionDays);Assert.True(status.MirrorConfigured);
   Assert.Equal("*-*-* 03:00:00 Asia/Shanghai",status.Schedule);Assert.Equal(new DateTimeOffset(2026,10,31,19,0,0,TimeSpan.Zero),status.NextRunAt);
   Assert.Equal(10,status.Records.Count);Assert.True(status.CanManage);Assert.StartsWith("monoflow-20261010",status.Records[0].Name);Assert.Equal(2,calls.Count);
   var serialized=JsonSerializer.Serialize(status);Assert.DoesNotContain("NEVER_RETURN_SECRET",serialized);Assert.DoesNotContain("/private-mirror",serialized);
   var client=new ServerRecoveryClient("/unused",true,_=>Task.FromResult(JsonSerializer.Serialize(status,new JsonSerializerOptions(JsonSerializerDefaults.Web))));
   Assert.Equal(10,(await client.ScheduledStatusAsync()).Records.Count);
  }
  finally{root.Delete(true);}
 }
 [Fact]public async Task Backup_status_is_read_only_and_cannot_take_a_requested_path_or_command()
 {
  var root=Directory.CreateTempSubdirectory("scheduled-control-test-");
  try
  {
   var host=new ServerRecoveryHost(new(root.FullName),_=>throw new InvalidOperationException("Must not dispatch recovery"),()=>throw new InvalidOperationException("Must not probe recovery"),()=>Task.FromResult(new ScheduledBackupStatus(true,"")));
   Assert.True(Assert.IsType<ScheduledBackupStatus>(await host.HandleControlAsync("{\"operation\":\"backup_status\"}")).Available);
   await Assert.ThrowsAsync<InvalidDataException>(()=>host.HandleControlAsync("{\"operation\":\"backup_status\",\"path\":\"/etc/shadow\"}"));
   Assert.Empty(root.GetFileSystemInfos());
  }
  finally{root.Delete(true);}
 }
 [Fact]public async Task Missing_units_are_distinct_from_an_unreachable_controller()
 {
  var root=Directory.CreateTempSubdirectory("scheduled-missing-test-");
  try
  {
   var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Deployment:Root",root.FullName}}).Build();
   var status=await new ScheduledBackupMonitor(new(config),config,_=>Task.FromResult("LoadState=not-found\nActiveState=inactive\nNextElapseUSecRealtime=n/a")).ReadAsync();
   Assert.True(status.Available);Assert.False(status.Installed);Assert.Null(status.NextRunAt);Assert.Null(status.LastAttemptAt);Assert.Empty(status.Records);
  }
  finally{root.Delete(true);}
 }
 [Theory][InlineData("{\"error\":\"invalid_operation SECRET\"}")][InlineData("invalid JSON SECRET")]
 public async Task Older_or_unavailable_controller_is_not_reported_as_disabled(string response)
 {
  var status=await new ServerRecoveryClient("/unused",true,_=>Task.FromResult(response)).ScheduledStatusAsync();
  Assert.False(status.Available);Assert.DoesNotContain("SECRET",status.Message);
  Assert.False((await new ServerRecoveryClient("/unused",false,_=>throw new InvalidOperationException()).ScheduledStatusAsync()).Available);
 }
 [Theory][InlineData("n/a")][InlineData("")][InlineData(null)]
 public void Missing_timestamp_remains_unknown(string? value)=>Assert.Null(ScheduledBackupMonitor.Timestamp(value));
}
