using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Npgsql;

namespace MonoFlow.Infrastructure;

public static class ProductionSettings
{
 public const string FileName="appsettings.Production.json";

 // appsettings.Production.json lives beside appsettings.json in the application directory.
 // Load it explicitly so settings still work for one-shot commands run with the app as cwd.
 // Keep the normal .NET precedence: application JSON < production JSON < environment/CLI.
 public static void AddServerFile(ConfigurationManager configuration,string directory)
 {
  var path=Path.Combine(directory,FileName);
  var source=new JsonConfigurationSource{Path=path,Optional=true,ReloadOnChange=false};
  source.ResolveFileProvider();
  var index=configuration.Sources.Select((value,i)=>(value,i)).Where(x=>x.value is JsonConfigurationSource).Select(x=>x.i+1).DefaultIfEmpty(0).Max();
  configuration.Sources.Insert(index,source);
 }

 // The shell owns locking, backups, ownership and the final rename. Never start the web host here.
 public static int Export(string[] args)
 {
  try
  {
   if(args.Length is <3 or >4||args.Length==4&&args[3]!="--from-env")throw new InvalidOperationException("修复参数不正确。");
   var environment=new ConfigurationBuilder().AddEnvironmentVariables().Build();
   var configDirectory=args[0];var jsonDirectory=args[1];var stage=args[2];
   var path=Path.Combine(jsonDirectory,FileName);
   var result=Prepare(File.Exists(path)?File.ReadAllText(path):null,
    File.ReadAllText(Path.Combine(configDirectory,"monoflow.env")),environment.GetConnectionString("MonoFlow"),args.Length==4);
   File.WriteAllText(Path.Combine(stage,FileName),result.Json);
   File.WriteAllText(Path.Combine(stage,"monoflow.env"),result.Environment);
   Console.WriteLine("连接配置校验通过，已生成候选文件（未修改部署配置）。");
   return 0;
  }
  catch(Exception error)when(error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException)
  {
   // JSON/connection parser exceptions can include credentials. Only our fixed validation text is safe.
   Console.Error.WriteLine(error is SettingsException?error.Message:"读取或生成配置失败，请检查文件格式、权限及参数；未输出连接信息。");return 1;
  }
 }

 internal static (string Json,string Environment) Prepare(string? json,string environment,string? connection,bool fromEnvironment=false)
 {
  var document=json is null?new JsonObject():JsonNode.Parse(json,new JsonNodeOptions{PropertyNameCaseInsensitive=true},new JsonDocumentOptions{CommentHandling=JsonCommentHandling.Skip,AllowTrailingCommas=true}) as JsonObject
   ??throw new SettingsException("生产配置必须为 JSON 对象。");
  // A flattened key would otherwise compete with the nested key when .NET loads this JSON.
  if(document.Any(p=>p.Key.StartsWith("ConnectionStrings:",StringComparison.OrdinalIgnoreCase)))throw new SettingsException("请先将 ConnectionStrings 配置整理为嵌套 JSON 对象。");
  var section=document["ConnectionStrings"] as JsonObject;
  if(section is null&&document["ConnectionStrings"] is not null)throw new SettingsException("ConnectionStrings 必须为 JSON 对象。");
  var existing=section?["MonoFlow"]?.GetValue<string>();
  if(string.IsNullOrWhiteSpace(connection))connection=existing;
  if(string.IsNullOrWhiteSpace(connection))throw new SettingsException("环境文件和 appsettings.Production.json 均无数据库连接配置，未执行迁移；请从 config/before-production-json-*、定时备份或运行进程恢复后再试。");
  var parsed=new NpgsqlConnectionStringBuilder(connection);
  if(string.IsNullOrWhiteSpace(parsed.Host)||string.IsNullOrWhiteSpace(parsed.Database)||string.IsNullOrWhiteSpace(parsed.Username))throw new SettingsException("连接配置缺少 Host、Database 或 Username，未执行迁移。");
  if(!string.IsNullOrWhiteSpace(existing)&&!new NpgsqlConnectionStringBuilder(existing).EquivalentTo(parsed)&&!fromEnvironment)
   throw new SettingsException("JSON 与环境文件的连接不同，未修改。确认以环境文件为准时使用 --from-env（会先备份）。");
  section??=new JsonObject();section["MonoFlow"]=connection;document["ConnectionStrings"]=section;
  return(document.ToJsonString(new JsonSerializerOptions{WriteIndented=true})+"\n",RemoveConnection(environment));
 }

 internal static string RemoveConnection(string text)
 {
  var retained=new List<string>();
  foreach(var original in text.Split('\n'))
  {
   var line=original.Trim();
   if(line.Length==0||line.StartsWith('#')||line.StartsWith(';')){retained.Add(original);continue;}
   var equal=line.IndexOf('=');
   if(equal<1||!Regex.IsMatch(line[..equal],@"^[A-Za-z_][A-Za-z0-9_]*$"))throw new SettingsException("环境文件含非标准赋值，未修改；请先整理为单行 KEY=value。");
   // systemd decodes the values. We only validate single-line records before removing a key;
   // never evaluate shell expressions or accidentally delete a line inside a multiline value.
   var value=line[(equal+1)..].Trim();char quote='\0';var escaped=false;
   foreach(var c in value)
   {
    if(escaped){escaped=false;continue;}
    if(c=='\\'&&quote!='\''){escaped=true;continue;}
    if(quote!='\0'){if(c==quote)quote='\0';}
    else if(c is '\'' or '"')quote=c;
   }
   if(escaped||quote!='\0')throw new SettingsException("环境文件含跨行赋值，未修改；请先整理为单行 KEY=value。");
   if(!line[..equal].Equals("ConnectionStrings__MonoFlow",StringComparison.OrdinalIgnoreCase))retained.Add(original);
  }
  return string.Join('\n',retained);
 }
 sealed class SettingsException(string message):InvalidOperationException(message);
}
