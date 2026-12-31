using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Npgsql;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed class BackupRecoveryTests
{
 [PostgreSqlFact]
 public Task Formal_recovery_restores_files_as_runtime_role_and_preserves_original_data_and_model_configuration()=>DbUpMigrationTests.InDatabase(async connection=>
 {
  var root=Directory.CreateTempSubdirectory("formal-recovery-").FullName;
  if(OperatingSystem.IsMacOS()&&root.StartsWith("/var/",StringComparison.Ordinal))root="/private"+root;
  var role="monoflow_recovery_test_"+Guid.NewGuid().ToString("N");
  await using var admin=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"));await admin.OpenAsync();
  string? restoredDatabase=null;
  try
  {
   await admin.ExecuteAsync("CREATE ROLE "+role+" LOGIN NOSUPERUSER");
   var files=new LocalFileStorage(Path.Combine(root,"source-files"));await using var source=new Database(connection,files);
   await source.MigrateAsync();await source.BootstrapAsync("admin","管理员","long-test-password");
   await using var sql=new NpgsqlConnection(connection);await sql.OpenAsync();
   var company=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM companies");var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users");
   var file=await files.WriteAsync(new MemoryStream([1,2,3,4]));
   await sql.ExecuteAsync("INSERT INTO stored_files(id,company_id,name,content_type,size,sha256,created_by) VALUES(@Id,@company,'recovery.bin','application/octet-stream',@Size,@Sha256,@user)",new{file.Id,company,file.Size,file.Sha256,user});
   var endpoint=Guid.NewGuid();var version=Guid.NewGuid();
   await sql.ExecuteAsync("INSERT INTO model_endpoints(id,company_id,current_revision,created_by) VALUES(@endpoint,@company,1,@user); INSERT INTO model_endpoint_versions(id,company_id,endpoint_id,revision,name,base_url,model,context_window,tools,images,ciphertext,created_by) VALUES(@version,@company,@endpoint,1,'recovery model','https://example.invalid','test',4096,true,false,'encrypted-test',@user); UPDATE model_endpoints SET active_version_id=@version WHERE id=@endpoint",new{endpoint,company,user,version});
   var bundle=await new BackupService(source,files).CreateExclusiveAsync(Path.Combine(root,"backups"),connection);
   await sql.ExecuteAsync("UPDATE companies SET name='unchanged live data'");
   var runtime=new NpgsqlConnectionStringBuilder(connection){Username=role};
   var resultPath=await BackupService.RestoreForRecoveryAsync(bundle,Path.Combine(root,"output"),Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN")!,runtime.ConnectionString,prepareOnly:true);
   var prepared=BackupService.ReadRecoveryResult(resultPath);restoredDatabase=prepared.Database;
   Assert.Equal("prepared",prepared.Status);Assert.True(File.Exists(Path.Combine(prepared.FilesRoot,"recovery-incomplete.json")));
   await BackupService.VerifyRecoveryResultAsync(bundle,resultPath,runtime.ConnectionString);
   Assert.Equal("ready_for_manual_switch",BackupService.ReadRecoveryResult(resultPath).Status);Assert.False(File.Exists(Path.Combine(prepared.FilesRoot,"recovery-incomplete.json")));
   Assert.Equal(new byte[]{1,2,3,4},await File.ReadAllBytesAsync(Path.Combine(prepared.FilesRoot,file.Id.ToString("N")+".bin")));
   runtime.Database=prepared.Database;await using var restored=new NpgsqlConnection(runtime.ConnectionString);await restored.OpenAsync();
   Assert.Equal(role,await restored.ExecuteScalarAsync<string>("SELECT current_user"));
   Assert.Equal(role,await restored.ExecuteScalarAsync<string>("SELECT tableowner FROM pg_tables WHERE schemaname='public' AND tablename='companies'"));
   Assert.Equal(version,await restored.ExecuteScalarAsync<Guid>("SELECT active_version_id FROM model_endpoints WHERE id=@endpoint",new{endpoint}));
   Assert.Equal("unchanged live data",await sql.ExecuteScalarAsync<string>("SELECT name FROM companies"));
   Assert.NotEqual("unchanged live data",await restored.ExecuteScalarAsync<string>("SELECT name FROM companies"));
  }
  finally
  {
   // Names belong exclusively to this test. Keep cleanup independent of the application connection pool.
   NpgsqlConnection.ClearAllPools();
   if(restoredDatabase is not null)await admin.ExecuteAsync("DROP DATABASE "+new NpgsqlCommandBuilder().QuoteIdentifier(restoredDatabase)+" WITH (FORCE)");
   await admin.ExecuteAsync("DROP ROLE IF EXISTS "+role);Directory.Delete(root,true);
  }
 });
 [Theory]
 [InlineData("Host=localhost;Username=app", "Host=localhost;Username=app")]
 [InlineData("Host=localhost;Username=admin", "Host=remote;Username=app")]
 [InlineData("Host=localhost;Port=5433;Username=admin", "Host=localhost;Username=app")]
 public void Recovery_rejects_same_identity_or_different_server(string admin,string runtime)=>Assert.Throws<InvalidOperationException>(()=>BackupService.RecoveryConnections(admin,runtime));

 [Fact]
 public void Administrator_connects_to_maintenance_database_and_runtime_credentials_are_preserved()
 {
  var (admin,runtime)=BackupService.RecoveryConnections("Host=localhost;Database=broken;Username=admin","Host=localhost;Database=missing;Username=app;Password=test");
  Assert.Equal("postgres",admin.Database);Assert.Equal("missing",runtime.Database);Assert.Equal("test",runtime.Password);
 }

 [Fact]
 public void Restore_list_keeps_business_objects_and_excludes_only_preinstalled_vector_extension()
 {
  var listing="1; 0 0 EXTENSION - vector\n2; 0 0 COMMENT - EXTENSION vector\n3; 0 0 TABLE public vector app\n4; 0 0 EXTENSION - vector_other\n5; 0 0 TABLE public orders app";
  var toc=BackupService.RecoveryToc(listing);
  Assert.DoesNotContain("1;",toc);Assert.DoesNotContain("2;",toc);Assert.Contains("3;",toc);Assert.Contains("4;",toc);Assert.Contains("5;",toc);
 }

 [Theory][InlineData("valid")][InlineData("dump")][InlineData("file")][InlineData("duplicate")][InlineData("missing")]
 public async Task Bundle_check_covers_all_objects_without_database_or_output_writes(string scenario)
 {
  var root=Directory.CreateTempSubdirectory("recovery-test-").FullName;
  // macOS exposes the temp directory through /var -> /private/var; use its actual path for this test.
  if(OperatingSystem.IsMacOS()&&root.StartsWith("/var/",StringComparison.Ordinal))root="/private"+root;
  try
  {
   Directory.CreateDirectory(Path.Combine(root,"files"));var key=Guid.NewGuid();byte[] bytes=[1,2,3];var hash=Convert.ToHexString(SHA256.HashData(bytes));
   var dump=Path.Combine(root,"database.dump");var file=Path.Combine(root,"files",key.ToString("N")+".bin");
   await File.WriteAllBytesAsync(dump,bytes);await File.WriteAllBytesAsync(file,bytes);
   var entries=new[]{new{key,sha256=hash.ToLowerInvariant()}};
   await File.WriteAllTextAsync(Path.Combine(root,"manifest.json"),JsonSerializer.Serialize(new{schemaVersion=2,databaseSha256=hash,files=scenario=="duplicate"?entries.Concat(entries).ToArray():entries}));
   if(scenario=="dump")await File.AppendAllTextAsync(dump,"corrupt");
   if(scenario=="file")await File.AppendAllTextAsync(file,"corrupt");
   if(scenario=="missing")File.Delete(file);
   var before=Directory.GetFileSystemEntries(root,"*",SearchOption.AllDirectories);
   if(scenario=="valid")Assert.Equal(hash,(await BackupService.ValidateRecoveryBundleAsync(root))[key]);
   else await Assert.ThrowsAnyAsync<Exception>(()=>BackupService.ValidateRecoveryBundleAsync(root));
   Assert.Equal(before,Directory.GetFileSystemEntries(root,"*",SearchOption.AllDirectories));
  }
  finally{Directory.Delete(root,true);}
 }
}
