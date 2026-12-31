using Microsoft.Extensions.Configuration;

namespace MonoFlow.Infrastructure;

// Deployment__Root is written by the installer, never supplied by a recovery request.
// Absence keeps existing split-directory installations operational during an upgrade.
public sealed class LinuxInstallationPaths
{
 public LinuxInstallationPaths(IConfiguration configuration)
 {
  var value=configuration["Deployment:Root"];
  if(string.IsNullOrWhiteSpace(value)){Root="/opt/monoflow";App=Root+"/current/app";Data="/var/lib/monoflow";Config="/etc/monoflow";Recovery=RecoveryStateStore.DefaultRoot;Backups=Data+"/backups";return;}
  if(!value.StartsWith('/')||value.Any(char.IsControl)||value.Contains('\\'))throw new InvalidOperationException("Deployment root must be an absolute Linux directory.");
  Root=Path.GetFullPath(value).TrimEnd('/');
  if(Root.Length==0)throw new InvalidOperationException("Deployment root cannot be the filesystem root.");
  App=Root+"/app";Data=Root+"/data";Config=Root+"/config";Recovery=Data+"/recovery";Backups=Root+"/backups/manual";
 }
 public string Root{get;}
 public string App{get;}
 public string Data{get;}
 public string Config{get;}
 public string Recovery{get;}
 public string Backups{get;}
 public string ScheduledBackups=>Backups==Data+"/backups"?Data+"/scheduled-backups":Root+"/backups/scheduled";
 public string MaintenancePath=>Recovery+"/maintenance.json";
}
