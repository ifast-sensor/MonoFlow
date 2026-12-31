using Dapper;
using Npgsql;
namespace MonoFlow.Infrastructure;

// A dedicated, non-pooled connection owns the lock. Closing it (including process exit)
// releases ownership; elapsed time alone never makes a running job stale.
internal static class BackupOperationLease
{
 public static async Task<NpgsqlConnection?> TryAcquireAsync(string connectionString)
 {
  var connection=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString){Pooling=false}.ConnectionString);
  try
  {
   await connection.OpenAsync();
   if(await connection.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_lock(723628153)"))return connection;
   await connection.DisposeAsync();return null;
  }
  catch{await connection.DisposeAsync();throw;}
 }
}
