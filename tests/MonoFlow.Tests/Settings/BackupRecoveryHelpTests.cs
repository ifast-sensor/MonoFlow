using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class BackupRecoveryHelpTests
{
 [Fact]
 public void Windows_uses_actual_paths_and_literal_PowerShell_arguments()
 {
  var help=BackupRecoveryHelp.Create("windows",@"D:\Backup O'Brien\$(bad)`x",true,@"C:\Mono Flow\app",@"C:\Mono Flow\scripts\restore-windows.ps1");
  Assert.False(help.CanUsePage);Assert.Contains("Windows",help.Message);
  Assert.Equal(@"pwsh -File 'C:\Mono Flow\scripts\restore-windows.ps1' -AppDirectory 'C:\Mono Flow\app' -Bundle 'D:\Backup O''Brien\$(bad)`x'",help.Command);
  Assert.DoesNotContain("-Execute",help.Command);Assert.Contains("仅校验",help.Notice);
  Assert.Contains("-Bundle 'D:\\Backup O''Brien\\$(bad)`x' -OutputDirectory $recoveryOutput -Execute",help.RecoveryCommand);
  Assert.Contains("-AsSecureString",help.RecoveryCommand);Assert.Contains("finally",help.RecoveryCommand);Assert.Contains("Remove-Item Env:Recovery__AdminConnection, Env:ConnectionStrings__MonoFlow",help.RecoveryCommand);
 }
 [Fact]
 public void Linux_custom_paths_use_manual_entry_and_shell_quoting()
 {
  var help=BackupRecoveryHelp.Create("linux","/mnt/backup's/$(bad)",true,"/srv/Mono Flow/app","/srv/Mono Flow/scripts/restore-manual.sh");
  Assert.False(help.CanUsePage);Assert.Contains("Linux",help.Message);
  Assert.Equal("bash '/srv/Mono Flow/scripts/restore-manual.sh' '/srv/Mono Flow/app' '/mnt/backup'\"'\"'s/$(bad)'",help.Command);
  Assert.DoesNotContain("--execute",help.Command);Assert.DoesNotContain("/opt/",help.Command);
  Assert.Contains(help.Command+" \"$recovery_output\" --execute",help.RecoveryCommand);
  Assert.StartsWith("(\n",help.RecoveryCommand);Assert.EndsWith("\n)",help.RecoveryCommand);Assert.Contains("read -r -s",help.RecoveryCommand);Assert.Contains("export Recovery__AdminConnection ConnectionStrings__MonoFlow",help.RecoveryCommand);
 }
 [Fact]
 public void Bundle_missing_on_this_server_blocks_the_page_button_with_a_clear_reason()
 {
  var help=BackupRecoveryHelp.Create("linux","/var/lib/monoflow/backups/monoflow-20261021T045026-687517b7",true,"/app","/scripts/restore",bundlePresent:false);
  Assert.False(help.CanUsePage);Assert.Contains("不在这台服务器上",help.Message);Assert.NotEmpty(help.Command);
 }
 [Fact]
 public void Any_configured_backup_directory_can_use_the_page_not_only_the_default_one()
  =>Assert.True(BackupRecoveryHelp.Create("linux","/var/www/site/backups/monoflow-20261021T045026-687517b7",true,"/app","/scripts/restore",bundlePresent:true).CanUsePage);
 [Theory]
 [InlineData("linux","/var/lib/monoflow/backups/monoflow-20261021T045026-687517b7",true,true)]
 [InlineData("linux","/var/lib/monoflow/backups/monoflow-20261021T045026-687517b7",false,false)]
 [InlineData("linux","/var/lib/monoflow/backups/../monoflow-20261021T045026-687517b7",true,false)]
 [InlineData("windows",@"D:\Backups\bundle",true,false)]
 public void Page_restore_requires_Linux_controller_and_standard_bundle(string system,string path,bool available,bool expected)
  =>Assert.Equal(expected,BackupRecoveryHelp.Create(system,path,available,"/app",null).CanUsePage);
 [Theory]
 [InlineData("windows","/var/backups/bundle")]
 [InlineData("linux",@"D:\Backups\bundle")]
 [InlineData("windows","D:\\Backups\\bundle\ncommand")]
 public void Foreign_or_multiline_paths_never_produce_commands(string system,string path)
 {
  var help=BackupRecoveryHelp.Create(system,path,false,"/app","/scripts/restore");
  Assert.Empty(help.Command);Assert.Empty(help.RecoveryCommand);Assert.Contains("路径不适用",help.Notice);Assert.False(help.CanUsePage);
 }
 [Theory][InlineData("macos")][InlineData("other")]
 public void Unsupported_server_never_suggests_a_foreign_script(string system)
 {
  var help=BackupRecoveryHelp.Create(system,"/backups/bundle",true,"/app","/scripts/restore");
  Assert.Empty(help.Command);Assert.Empty(help.RecoveryCommand);Assert.False(help.CanUsePage);
 }
 [Fact]
 public void Missing_script_does_not_invent_an_installation_path()
 {
  var help=BackupRecoveryHelp.Create("linux","/backups/bundle",false,"/app",null);
  Assert.Empty(help.Command);Assert.Empty(help.RecoveryCommand);Assert.Contains("未找到恢复脚本",help.Notice);
 }
}
