using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Npgsql;
namespace MonoFlow.Infrastructure;
// Only called inside a business transaction after the owning service has authorized the operation.
internal sealed class FileService(NpgsqlConnection connection,NpgsqlTransaction transaction,IFileStorage storage)
{
 public async Task<Guid> UploadAsync(Actor actor,string name,string contentType,byte[] data,string expectedHash)
 {
  await using var stream=new MemoryStream(data,false);var file=await storage.WriteAsync(stream);
  if(file.Sha256!=expectedHash)throw new InvalidOperationException("Uploaded file checksum mismatch");
  await connection.ExecuteAsync("INSERT INTO stored_files(id,company_id,name,content_type,size,sha256,created_by) VALUES(@Id,@CompanyId,@name,@contentType,@Size,@Sha256,@by)",new{file.Id,actor.CompanyId,name,contentType,file.Size,file.Sha256,by=actor.Id},transaction);return file.Id;
 }
}
