using Dapper;
using Npgsql;
namespace MonoFlow.Infrastructure;

// Schema maintenance and physical-file reclamation are separate gates.
internal static class DatabaseLocks
{
 internal const long Upgrade=723628155, Files=723628152;
 internal static Task EnterAsync(NpgsqlConnection connection,NpgsqlTransaction transaction,long key)=>
  connection.ExecuteAsync($"SET LOCAL lock_timeout='5s'; SELECT pg_advisory_xact_lock_shared({key}); SET LOCAL lock_timeout='0'",transaction:transaction);
}
