using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;

namespace MonoFlow.Tests;

public sealed class ProductionSettingsTests
{
 const string Connection="Host=localhost;Database=monoflow;Username=monoflow";
 [Fact]public void Migration_preserves_special_characters_and_other_settings_and_is_repeatable()
 {
  var connection=new NpgsqlConnectionStringBuilder(Connection){Password="p$()`\\\";汉字'"}.ConnectionString;
  const string environment="# existing\r\nConnectionStrings__MonoFlow=\"placeholder\"\r\nStorage__Root=/data/files\r\nSecurity__ModelKeyRing=/keys\r\n";
  var first=ProductionSettings.Prepare("{\"Logging\":{\"LogLevel\":{\"Default\":\"Warning\"}},\"ConnectionStrings\":{\"Other\":\"keep\"}}",environment,connection);
  var parsed=JsonNode.Parse(first.Json)!;
  Assert.Equal(connection,parsed["ConnectionStrings"]!["MonoFlow"]!.GetValue<string>());
  Assert.Equal("keep",parsed["ConnectionStrings"]!["Other"]!.GetValue<string>());
  Assert.Equal("Warning",parsed["Logging"]!["LogLevel"]!["Default"]!.GetValue<string>());
  Assert.Equal("# existing\r\nStorage__Root=/data/files\r\nSecurity__ModelKeyRing=/keys\r\n",first.Environment);
  var repeated=ProductionSettings.Prepare(first.Json,first.Environment,null);
  Assert.Equal(first,repeated);
 }
 [Fact]public void Conflict_is_explicit_and_never_discloses_credentials()
 {
  var old=new NpgsqlConnectionStringBuilder(Connection){Password="old-secret"}.ConnectionString;
  var next=new NpgsqlConnectionStringBuilder(Connection){Password="new-secret"}.ConnectionString;
  var json=ProductionSettings.Prepare(null,"",old).Json;
  var error=Assert.ThrowsAny<InvalidOperationException>(()=>ProductionSettings.Prepare(json,"",next));
  Assert.Contains("--from-env",error.Message);Assert.DoesNotContain("secret",error.Message);
  Assert.Equal(next,JsonNode.Parse(ProductionSettings.Prepare(json,"",next,true).Json)!["ConnectionStrings"]!["MonoFlow"]!.GetValue<string>());
 }
 [Theory]
 [InlineData("OTHER='first\nConnectionStrings__MonoFlow=literal\nlast'\n")]
 [InlineData("ConnectionStrings__MonoFlow=first\\\ncontinued\n")]
 [InlineData("export ConnectionStrings__MonoFlow=invalid\n")]
 public void Unsupported_environment_syntax_is_rejected_without_partial_conversion(string text)
 {Assert.ThrowsAny<InvalidOperationException>(()=>ProductionSettings.Prepare(null,text,Connection));}
 [Fact]public void All_duplicate_connection_assignments_are_removed_without_executing_values()
 {
  var result=ProductionSettings.Prepare(null,"ConnectionStrings__MonoFlow='first'\nconnectionstrings__monoflow=second\nOTHER=\"$(touch /unused)\"\n",Connection);
  Assert.Equal("OTHER=\"$(touch /unused)\"\n",result.Environment);
 }
 [Theory]
 [InlineData(null)]
 [InlineData("Host=localhost")]
 [InlineData("")]
 public void Missing_or_incomplete_connection_is_rejected(string? connection)
 {Assert.ThrowsAny<InvalidOperationException>(()=>ProductionSettings.Prepare(null,"",connection));}
 [Fact]public void Nested_case_insensitive_json_is_updated_and_flattened_ambiguity_is_rejected()
 {
  var json=ProductionSettings.Prepare("{\"connectionstrings\":{\"monoflow\":\"\"}}","",Connection).Json;
  using var configuration=new ConfigurationManager();configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)));
  Assert.Equal(Connection,configuration.GetConnectionString("MonoFlow"));
  Assert.ThrowsAny<InvalidOperationException>(()=>ProductionSettings.Prepare("{\"ConnectionStrings:MonoFlow\":\"old\"}","",Connection));
 }
 [Fact]public void Server_json_overrides_app_json_but_environment_and_cli_still_win()
 {
  var root=Directory.CreateTempSubdirectory("production-settings-");
  try
  {
   File.WriteAllText(Path.Combine(root.FullName,"appsettings.json"),"{\"ConnectionStrings\":{\"MonoFlow\":\"app\"}}");
   File.WriteAllText(Path.Combine(root.FullName,ProductionSettings.FileName),"{\"ConnectionStrings\":{\"MonoFlow\":\"server\"}}");
   foreach(var environment in new[]{false,true})foreach(var commandLine in new[]{false,true})
   {
    using var configuration=new ConfigurationManager();configuration.AddJsonFile(Path.Combine(root.FullName,"appsettings.json"));
    // An in-memory provider models explicit process overrides without mutating global environment.
    if(environment)configuration.AddInMemoryCollection(new Dictionary<string,string?>{{"ConnectionStrings:MonoFlow","environment"}});
    if(commandLine)configuration.AddCommandLine(["--ConnectionStrings:MonoFlow=cli"]);
    ProductionSettings.AddServerFile(configuration,root.FullName);
    Assert.Equal(commandLine?"cli":environment?"environment":"server",configuration.GetConnectionString("MonoFlow"));
   }
   File.Delete(Path.Combine(root.FullName,ProductionSettings.FileName));
   using var legacy=new ConfigurationManager();legacy.AddInMemoryCollection(new Dictionary<string,string?>{{"ConnectionStrings:MonoFlow","legacy"}});
   ProductionSettings.AddServerFile(legacy,root.FullName);Assert.Equal("legacy",legacy.GetConnectionString("MonoFlow"));
  }
  finally{root.Delete(true);}
 }
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Backup_manifest_accepts_legacy_and_json_bundles_and_detects_tampering(bool withJson)
 {
  var root=Directory.CreateTempSubdirectory("production-backup-");
  try
  {
   Directory.CreateDirectory(Path.Combine(root.FullName,"keys"));
   var names=withJson?new[]{"monoflow.env",ProductionSettings.FileName}:new[]{"monoflow.env"};
   foreach(var name in names)await File.WriteAllTextAsync(Path.Combine(root.FullName,name),name);
   var manifest=names.Select(name=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))+"  "+name);
   await File.WriteAllLinesAsync(Path.Combine(root.FullName,"keys.sha256"),manifest);
   await RecoveryRunner.VerifyExtrasAsync(root.FullName,default);
   await File.WriteAllTextAsync(Path.Combine(root.FullName,names[^1]),"tampered");
   await Assert.ThrowsAsync<InvalidDataException>(()=>RecoveryRunner.VerifyExtrasAsync(root.FullName,default));
  }
  finally{root.Delete(true);}
 }
}
