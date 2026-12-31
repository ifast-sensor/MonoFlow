using Microsoft.Extensions.Configuration;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class LinuxInstallationPathsTests
{
 static LinuxInstallationPaths Paths(string? root)=>new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Deployment:Root",root}}).Build());
 [Fact]public void Legacy_installation_preserves_all_existing_locations()
 {
  var paths=Paths(null);
  Assert.Equal("/opt/monoflow",paths.Root);Assert.Equal("/opt/monoflow/current/app",paths.App);Assert.Equal("/etc/monoflow",paths.Config);
  Assert.Equal("/var/lib/monoflow",paths.Data);Assert.Equal("/var/lib/monoflow/backups",paths.Backups);
  Assert.Equal("/var/lib/monoflow/scheduled-backups",paths.ScheduledBackups);
  Assert.Equal("/var/lib/monoflow-recovery/maintenance.json",paths.MaintenancePath);
 }
 [Fact]public void Single_root_keeps_config_data_backups_and_recovery_together()
 {
  var paths=Paths("/var/www/example.com/monoflow/");
  Assert.Equal("/var/www/example.com/monoflow/config",paths.Config);Assert.Equal(paths.Root+"/app",paths.App);
  Assert.Equal(paths.Root+"/data",paths.Data);Assert.Equal(paths.Root+"/backups/manual",paths.Backups);
  Assert.Equal(paths.Root+"/backups/scheduled",paths.ScheduledBackups);
  Assert.Equal(paths.Data+"/recovery/maintenance.json",paths.MaintenancePath);
 }
 [Theory][InlineData("relative")][InlineData("/")][InlineData("/tmp/bad\npath")][InlineData(@"C:\app")]
 public void Invalid_root_is_rejected(string root)=>Assert.Throws<InvalidOperationException>(()=>Paths(root));
 [Fact]public void Restoring_foreign_config_cannot_move_this_installation_or_maintenance_signal()
 {
  var configuration=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"Deployment:Root","/srv/current"},{"Backup:Directory","/srv/current/backups/manual"}}).Build();
  var text=RecoveryRunner.PreserveInstallationSettings("deployment__root = /foreign\nRecovery__MaintenancePath=/foreign/maintenance.json\nBackup__Directory=/foreign/backup\nBusiness__Option=keep\n",configuration);
  Assert.DoesNotContain("/foreign",text);Assert.Contains("Deployment__Root=\"/srv/current\"",text);Assert.Contains("Business__Option=keep",text);
  var legacy=RecoveryRunner.PreserveInstallationSettings(text,new ConfigurationBuilder().Build());
  Assert.DoesNotContain("Deployment__Root",legacy);Assert.DoesNotContain("Recovery__MaintenancePath",legacy);
 }
 [Fact]public void Standard_linux_help_uses_actual_entry_and_quotes_bundle_without_connection_prompts()
 {
  var help=BackupRecoveryHelp.Create("linux","/backup's/$(bad)",false,"/srv/company/app","/srv/company/scripts/restore-linux.sh");
  Assert.Equal("sudo bash '/srv/company/scripts/restore-linux.sh' --check --bundle '/backup'\"'\"'s/$(bad)'",help.Command);
  Assert.Equal("sudo bash '/srv/company/scripts/restore-linux.sh' --cutover --bundle '/backup'\"'\"'s/$(bad)' --yes",help.RecoveryCommand);
  Assert.DoesNotContain("Connection",help.RecoveryCommand);Assert.DoesNotContain("--confirm",help.RecoveryCommand);
  Assert.Contains("覆盖线上数据",help.Notice);
 }
}
