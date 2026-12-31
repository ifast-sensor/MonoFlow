using Dapper;
using MonoFlow.Infrastructure;
using Npgsql;
namespace MonoFlow.Tests;
internal static class StoredFileTest
{
 public static async Task<byte[]> Read(Database db,NpgsqlConnection sql,string table,Guid id)
 {var file=await sql.ExecuteScalarAsync<Guid>($"SELECT file_id FROM {table} WHERE id=@id",new{id});return await File.ReadAllBytesAsync(db.Files.PathFor(file));}
 public static async Task Tamper(Database db,NpgsqlConnection sql,Guid id,byte[]? data=null)
 {var file=await sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM conversation_files WHERE id=@id",new{id});var path=db.Files.PathFor(file);if(data is null){data=await File.ReadAllBytesAsync(path);data[0]=88;}await File.WriteAllBytesAsync(path,data);}
}
