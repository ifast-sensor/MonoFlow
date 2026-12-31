using System.Text.RegularExpressions;
using MonoFlow.Application;

namespace MonoFlow.Web;

public sealed record BackupRecoveryHelp(string Message,string Command,bool CanUsePage=false,string Notice="")
{
 public string RecoveryCommand{get;init;}="";
 public static BackupRecoveryHelp Current(string bundle,bool pageAvailable,bool? serverVerified=null)
 {
  var system=OperatingSystem.IsWindows()?"windows":OperatingSystem.IsLinux()?"linux":OperatingSystem.IsMacOS()?"macos":"other";
  var name=system=="windows"?"restore-windows.ps1":system=="linux"&&(pageAvailable||!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("Deployment__Root")))?"restore-linux.sh":"restore-manual.sh";
  string? script=null;
  for(var directory=new DirectoryInfo(AppContext.BaseDirectory);directory is not null;directory=directory.Parent)
  {
   var candidate=Path.Combine(directory.FullName,"scripts",name);
   if(File.Exists(candidate)){script=candidate;break;}
  }
  return Create(system,bundle,pageAvailable,AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),script,serverVerified??BackupBundle.Restorable(bundle));
 }

 public static BackupRecoveryHelp Create(string system,string bundle,bool pageAvailable,string appDirectory,string? script,bool bundlePresent=true)
 {
  if(system=="macos")return new("这台服务器是 macOS 开发环境，不能在这里恢复。请在实际部署的 Windows 或 Linux 服务器上操作。","");
  if(system is not ("windows" or "linux"))return new("当前服务器系统没有配套恢复入口，请联系部署管理员。","");
  var windows=system=="windows";
  var message=windows
   ?"这台服务器是 Windows，不能在页面里恢复。需要管理员在服务器上执行下面的恢复命令。"
   :"这台服务器不能在页面里恢复（Linux 标准部署才支持）。需要管理员在服务器上执行下面的恢复命令。";
  // Use the server OS, never the browser OS or a drive letter alone. Foreign paths cannot be executed here.
  var valid=windows?Regex.IsMatch(bundle,@"\A(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+[\\/])"):bundle.StartsWith('/')&&!bundle.Contains('\\');
  if(!valid||bundle.Any(char.IsControl))return new(message,"",Notice:"这份备份的路径不适用当前服务器：需要先把完整备份包放到这台服务器上。");
  // 能不能点只看两件事：页面恢复入口已就绪，且这个目录本身是一个可恢复的备份包。
  var restorable=!windows&&pageAvailable&&BackupBundle.ShapeMatches(bundle);
  var standard=restorable&&bundlePresent;
  if(standard)message="可以直接恢复，期间系统会暂停访问，完成检查后自动恢复服务。";
  else if(restorable)message="这份备份不在这台服务器上，或目录不完整（需要 manifest.json、database.dump 和 files/）。把完整备份包放进应用的备份目录后刷新。";
  if(string.IsNullOrEmpty(script))return new(message,"",standard,"未找到恢复脚本：这台机器的程序目录附近没有恢复入口，请使用完整发布包。");
  static string PowerShell(string value)=>"'"+value.Replace("'","''")+"'";
  static string Shell(string value)=>"'"+value.Replace("'","'\"'\"'")+"'";
  if(!windows&&Path.GetFileName(script)=="restore-linux.sh")
  {
   var entry=$"sudo bash {Shell(script)}";
   return new(message,$"{entry} --check --bundle {Shell(bundle)}",standard,"校验命令只读；恢复命令自动读取本机部署配置，执行时需输入“覆盖线上数据”。")
   {RecoveryCommand=$"{entry} --cutover --bundle {Shell(bundle)} --yes"};
  }
  var command=windows
   ?$"pwsh -File {PowerShell(script)} -AppDirectory {PowerShell(appDirectory)} -Bundle {PowerShell(bundle)}"
   :$"bash {Shell(script)} {Shell(appDirectory)} {Shell(bundle)}";
  var recoveryCommand=windows
   ?$$"""
   try {
     $env:Recovery__AdminConnection = [System.Net.NetworkCredential]::new('', (Read-Host 'Recovery admin connection string' -AsSecureString)).Password
     $env:ConnectionStrings__MonoFlow = [System.Net.NetworkCredential]::new('', (Read-Host 'Runtime connection string (same PostgreSQL instance)' -AsSecureString)).Password
     $recoveryOutput = Read-Host 'Protected absolute output directory'
     & {{PowerShell(script)}} -AppDirectory {{PowerShell(appDirectory)}} -Bundle {{PowerShell(bundle)}} -OutputDirectory $recoveryOutput -Execute
   } finally {
     Remove-Item Env:Recovery__AdminConnection, Env:ConnectionStrings__MonoFlow -ErrorAction SilentlyContinue
   }
   """
   :$"""
   (
     set -e
     read -r -s -p 'Recovery admin connection string: ' Recovery__AdminConnection
     printf '\n'
     read -r -s -p 'Runtime connection string (same PostgreSQL instance): ' ConnectionStrings__MonoFlow
     printf '\n'
     read -r -p 'Protected absolute output directory: ' recovery_output
     export Recovery__AdminConnection ConnectionStrings__MonoFlow
     bash {Shell(script)} {Shell(appDirectory)} {Shell(bundle)} "$recovery_output" --execute
   )
   """;
  return new(message,command,standard,"校验命令只读，仅校验备份是否完整，不会执行恢复。") {RecoveryCommand=recoveryCommand};
 }
}
