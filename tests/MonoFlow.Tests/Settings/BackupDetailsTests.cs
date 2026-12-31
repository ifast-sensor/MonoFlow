using System.Text.Json;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed class BackupDetailsTests
{
 [Fact]
 public async Task Details_read_archive_size_and_manifest_without_claiming_integrity_verification()
 {
  var root=Directory.CreateTempSubdirectory("monoflow-backup-details-").FullName;
  try
  {
   // Deliberately not a restorable archive: metadata reads must never run pg_restore or report verification.
   await File.WriteAllBytesAsync(Path.Combine(root,"database.dump"),new byte[128]);
   await File.WriteAllTextAsync(Path.Combine(root,"manifest.json"),JsonSerializer.Serialize(new{schemaVersion=2,files=new[]{new{key=Guid.NewGuid(),sha256="not-verified"}}}));
   var id=Guid.NewGuid();var result=await BackupManagementService.ReadDetailsAsync(new(){Id=id,Bundle=root,State="ready"});
   Assert.Equal(id,result.Id);Assert.Equal(root,result.Directory);Assert.Equal(128L,result.DatabaseBytes);Assert.Equal(1L,result.FileCount);Assert.Empty(result.Notice);
   File.Delete(Path.Combine(root,"database.dump"));result=await BackupManagementService.ReadDetailsAsync(new(){Bundle=root});
   Assert.Null(result.DatabaseBytes);Assert.Null(result.FileCount);Assert.Contains("归档不存在",result.Notice);
  }
  finally{Directory.Delete(root,true);}
 }
 [Theory]
 [InlineData("invalid-json")]
 [InlineData("{\"schemaVersion\":1,\"files\":[]}")]
 [InlineData("{\"schemaVersion\":2,\"files\":{}}")]
 public async Task Unreadable_or_unsupported_manifest_keeps_path_and_size_without_false_zero_count(string manifest)
 {
  var root=Directory.CreateTempSubdirectory("monoflow-backup-details-").FullName;
  try
  {
   await File.WriteAllBytesAsync(Path.Combine(root,"database.dump"),[1,2,3]);await File.WriteAllTextAsync(Path.Combine(root,"manifest.json"),manifest);
   var result=await BackupManagementService.ReadDetailsAsync(new(){Bundle=root});
   Assert.Equal(root,result.Directory);Assert.Equal(3L,result.DatabaseBytes);Assert.Null(result.FileCount);Assert.NotEmpty(result.Notice);
  }
  finally{Directory.Delete(root,true);}
 }
 [Fact]
 public async Task Unfinished_backup_has_no_invented_directory_or_count()
 {
  var result=await BackupManagementService.ReadDetailsAsync(new(){State="failed"});Assert.Empty(result.Directory);Assert.Null(result.FileCount);Assert.Null(result.DatabaseBytes);Assert.NotEmpty(result.Notice);
 }
}
