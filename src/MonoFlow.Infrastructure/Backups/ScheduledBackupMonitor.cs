using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using MonoFlow.Application;

namespace MonoFlow.Infrastructure;

// 只读探测服务器定时备份元数据；不返回配置正文、密钥或日志原文。
internal sealed class ScheduledBackupMonitor(LinuxInstallationPaths paths,IConfiguration configuration,Func<string[],Task<string>> systemctl)
{
 public async Task<ScheduledBackupStatus> ReadAsync()
 {
  var timer=Properties(await systemctl(["show","monoflow-backup.timer","--property=LoadState,UnitFileState,ActiveState,NextElapseUSecRealtime,TimersCalendar"]));
  var service=Properties(await systemctl(["show","monoflow-backup.service","--property=LoadState,ActiveState,Result,ExecMainStatus,ExecMainStartTimestamp"]));
  var archive=paths.ScheduledBackups;
  var records=new ScheduledBackupCatalog(archive).List();
  return new(true,"")
  {
   CanManage=true,Installed=timer.GetValueOrDefault("LoadState")=="loaded"&&service.GetValueOrDefault("LoadState")=="loaded",
   Enabled=timer.GetValueOrDefault("UnitFileState") is "enabled" or "enabled-runtime",
   TimerActive=timer.GetValueOrDefault("ActiveState")=="active",
   Running=service.GetValueOrDefault("ActiveState") is "active" or "activating" or "deactivating",
   Schedule=Calendar(timer.GetValueOrDefault("TimersCalendar", "")),NextRunAt=Timestamp(timer.GetValueOrDefault("NextElapseUSecRealtime")),
   LastAttemptAt=Timestamp(service.GetValueOrDefault("ExecMainStartTimestamp")),Result=service.GetValueOrDefault("Result", ""),
   ExitCode=int.TryParse(service.GetValueOrDefault("ExecMainStatus"),out var code)?code:0,
   Directory=archive,RetentionDays=int.TryParse(configuration["Backup:RetentionDays"],out var days)?days:14,
   MirrorConfigured=!string.IsNullOrWhiteSpace(configuration["Backup:MirrorDirectory"]),Records=records
  };
 }
 static Dictionary<string,string> Properties(string output)=>output.Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(line=>line.Split('=',2)).Where(p=>p.Length==2).ToDictionary(p=>p[0],p=>p[1]);
 static string Calendar(string value){var match=Regex.Match(value,@"OnCalendar=(.*?)(?:\s*;|\s*\})");return match.Success?match.Groups[1].Value:value;}
 internal static DateTimeOffset? Timestamp(string? value)
 {
  if(string.IsNullOrWhiteSpace(value)||value=="n/a")return null;
  // systemctl is invoked with LC_ALL=C and TZ=UTC; omit its weekday prefix.
  if(value.Length>4&&char.IsLetter(value[0])&&value[3]==' ')value=value[4..];
  value=value.Replace(" UTC"," +00:00",StringComparison.Ordinal);
  return DateTimeOffset.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var timestamp)?timestamp:null;
 }
}
