using Dapper;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentReadRevisionTests
{
 static Task InDatabase(Func<NpgsqlConnection,string,Task> check)=>DbUpMigrationTests.InDatabase(async cs=>{
  await using var db=new Database(cs);await db.MigrateAsync();await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
  await sql.ExecuteAsync("CREATE TABLE public.revision_probe(id integer PRIMARY KEY,value integer NOT NULL); INSERT INTO public.revision_probe SELECT n,0 FROM generate_series(1,8) n");
  await db.MigrateAsync();await check(sql,cs);
 });
 static Task<long> Revision(NpgsqlConnection sql,NpgsqlTransaction? tx=null)=>sql.ExecuteScalarAsync<long>("SELECT public.agent_read_revision()::bigint",transaction:tx);

 [PostgreSqlFact]public Task Serializable_writes_to_unrelated_tables_commit_even_after_statistics_and_compaction()=>InDatabase(async(reader,cs)=>{
  await reader.ExecuteAsync("CREATE TABLE revision_other(id integer PRIMARY KEY,value integer); INSERT INTO revision_other VALUES(1,0); SELECT public.ensure_agent_read_revision_triggers(); ANALYZE public.agent_read_revision_changes");
  await using var first=new NpgsqlConnection(cs);await first.OpenAsync();await using var second=new NpgsqlConnection(cs);await second.OpenAsync();
  for(var pass=0;pass<3;pass++){
   var before=await Revision(reader);
   await using var a=await first.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);await using var b=await second.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
   await first.ExecuteAsync("UPDATE revision_probe SET value=value+1 WHERE id=1",transaction:a);
   await second.ExecuteAsync("UPDATE revision_other SET value=value+1 WHERE id=1",transaction:b);
   // Compaction also must not make an already-open business transaction conflict.
   await reader.ExecuteAsync("SELECT public.compact_agent_read_revision(); ANALYZE public.agent_read_revision_changes");
   await a.CommitAsync();await b.CommitAsync();Assert.Equal(before+2,await Revision(reader));
  }
 });

 [PostgreSqlFact]public Task Revision_compaction_preserves_snapshots_and_late_commits_and_is_rollback_safe()=>InDatabase(async(sql,cs)=>{
  await sql.ExecuteAsync("UPDATE revision_probe SET value=1 WHERE id=1");var before=await Revision(sql);
  await using var writer=new NpgsqlConnection(cs);await writer.OpenAsync();await using var pending=await writer.BeginTransactionAsync();
  await writer.ExecuteAsync("UPDATE revision_probe SET value=2 WHERE id=2",transaction:pending);
  await using var snapshot=new NpgsqlConnection(cs);await snapshot.OpenAsync();await using var read=await snapshot.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
  Assert.Equal(before,await Revision(snapshot,read));
  await using(var rollback=await sql.BeginTransactionAsync()){
   Assert.True(await sql.ExecuteScalarAsync<long>("SELECT public.compact_agent_read_revision()",transaction:rollback)>0);
   Assert.Equal(before,await Revision(sql,rollback));await rollback.RollbackAsync();
  }
  await using var database=new Database(cs);Assert.True(await database.RunBusinessAsync(db=>db.CompactAgentReadRevisionAsync())>0);
  Assert.Equal(before,await Revision(sql));Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_read_revision_changes"));
  await pending.CommitAsync();Assert.Equal(before+1,await Revision(sql));Assert.Equal(before,await Revision(snapshot,read));
  Assert.Equal(1,await database.RunBusinessAsync(db=>db.CompactAgentReadRevisionAsync()));Assert.Equal(before+1,await Revision(sql));
  Assert.Equal(before,await Revision(snapshot,read));await read.CommitAsync();
  Assert.Equal(0,await database.RunBusinessAsync(db=>db.CompactAgentReadRevisionAsync()));
 });

 [PostgreSqlFact]public Task Installed_revision_tracking_allows_following_data_backfill_and_schema_migration()=>InDatabase(async(sql,cs)=>{
  var before=await Revision(sql);
  await DatabaseMigrator.UpgradeAsync(cs,[new DbUp.Engine.SqlScript("revision_backfill_probe.sql","UPDATE revision_probe SET value=7; ALTER TABLE revision_probe ADD COLUMN note text; UPDATE revision_probe SET note='kept';")]);
  Assert.Equal(8,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM revision_probe WHERE value=7 AND note='kept'"));Assert.True(await Revision(sql)>before);
 });

 [PostgreSqlFact]public Task Revision_compaction_is_bounded_and_does_not_change_the_visible_version()=>InDatabase(async(sql,cs)=>{
  await sql.ExecuteAsync("SELECT public.compact_agent_read_revision(); INSERT INTO agent_read_revision_changes SELECT true FROM generate_series(1,10001)");
  var before=await Revision(sql);await using var db=new Database(cs);
  Assert.Equal(10000,await db.RunBusinessAsync(w=>w.CompactAgentReadRevisionAsync()));Assert.Equal(before,await Revision(sql));
  Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_read_revision_changes"));
  Assert.Equal(1,await db.RunBusinessAsync(w=>w.CompactAgentReadRevisionAsync()));Assert.Equal(before,await Revision(sql));
 });

 [PostgreSqlFact]public Task Existing_sharded_revision_installation_upgrades_without_old_tables_or_deferred_triggers()=>DbUpMigrationTests.InEmptyDatabase(async cs=>{
  await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
  var scripts=DatabaseMigrator.UpgradeScripts().Where(s=>!s.Name.EndsWith("20261125_002_agent_read_revision_journal.sql")).ToArray();
  await DatabaseMigrator.UpgradeAsync(cs,scripts);await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var before=await Revision(sql);
  await using var db=new Database(cs);await db.MigrateAsync();Assert.True(await Revision(sql)>=before);
  Assert.Null(await sql.ExecuteScalarAsync<string>("SELECT to_regclass('public.agent_read_revision_counters')::text"));
  Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM pg_trigger WHERE tgname='agent_read_revision_changed' AND tgdeferrable"));
 });

 [PostgreSqlFact]public Task Revision_changes_only_with_committed_writes_including_transactions_already_open()=>InDatabase(async(reader,cs)=>{
  await using var writer=new NpgsqlConnection(cs);await writer.OpenAsync();
  await using(var pending=await writer.BeginTransactionAsync()){
   await writer.ExecuteAsync("UPDATE revision_probe SET value=1 WHERE id=1",transaction:pending);
   var before=await Revision(reader);Assert.Equal(before,await Revision(reader));
   await pending.CommitAsync();Assert.Equal(before+1,await Revision(reader));
  }
  var committed=await Revision(reader);
  await using(var rolledBack=await writer.BeginTransactionAsync()){
   await writer.ExecuteAsync("UPDATE revision_probe SET value=2; SET CONSTRAINTS ALL IMMEDIATE",transaction:rolledBack);
   Assert.Equal(committed+1,await Revision(writer,rolledBack));Assert.Equal(committed,await Revision(reader));
   await rolledBack.RollbackAsync();
  }
  Assert.Equal(committed,await Revision(reader));Assert.Equal(1,await reader.ExecuteScalarAsync<int>("SELECT value FROM revision_probe WHERE id=1"));
 });

 [PostgreSqlFact]public Task Revision_counts_bulk_transactions_once_and_handles_savepoints_noops_and_truncate()=>InDatabase(async(sql,_)=>{
  var before=await Revision(sql);
  await sql.ExecuteAsync("UPDATE revision_probe SET value=1 WHERE false; DELETE FROM revision_probe WHERE false");Assert.Equal(before,await Revision(sql));
  await using(var tx=await sql.BeginTransactionAsync()){
   await sql.ExecuteAsync("UPDATE revision_probe SET value=1; UPDATE revision_probe SET value=2; SET CONSTRAINTS ALL IMMEDIATE; UPDATE revision_probe SET value=3",transaction:tx);
   Assert.Equal(before+1,await Revision(sql,tx));await tx.CommitAsync();
  }
  Assert.Equal(before+1,await Revision(sql));
  await using(var tx=await sql.BeginTransactionAsync()){
   await sql.ExecuteAsync("SAVEPOINT undo; UPDATE revision_probe SET value=4; SET CONSTRAINTS ALL IMMEDIATE; ROLLBACK TO SAVEPOINT undo",transaction:tx);
   Assert.Equal(before+1,await Revision(sql,tx));await tx.CommitAsync();
  }
  Assert.Equal(before+1,await Revision(sql));
  await sql.ExecuteAsync("UPDATE revision_probe SET value=5 WHERE id=1");Assert.Equal(before+2,await Revision(sql));
  await using(var tx=await sql.BeginTransactionAsync()){
   await sql.ExecuteAsync("TRUNCATE revision_probe",transaction:tx);await tx.RollbackAsync();
  }
  Assert.Equal(before+2,await Revision(sql));Assert.Equal(8,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM revision_probe"));
  await sql.ExecuteAsync("TRUNCATE revision_probe");Assert.Equal(before+3,await Revision(sql));
 });

 [PostgreSqlFact]public Task Revision_and_view_data_share_the_same_repeatable_read_snapshot()=>InDatabase(async(reader,cs)=>{
  await using var writer=new NpgsqlConnection(cs);await writer.OpenAsync();
  await using(var tx=await reader.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead)){
   var before=await Revision(reader,tx);
   await writer.ExecuteAsync("UPDATE revision_probe SET value=1 WHERE id=1");
   Assert.Equal(before,await Revision(reader,tx));Assert.Equal(0,await reader.ExecuteScalarAsync<int>("SELECT value FROM revision_probe WHERE id=1",transaction:tx));
   Assert.Equal(before+1,await Revision(writer));await tx.CommitAsync();
  }
  Assert.Equal(1,await reader.ExecuteScalarAsync<int>("SELECT value FROM revision_probe WHERE id=1"));
 });

 [PostgreSqlFact]public Task Parallel_commits_each_advance_revision_without_losing_updates()=>InDatabase(async(reader,cs)=>{
  var before=await Revision(reader);var ready=0;var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var writers=Enumerable.Range(1,8).Select(async id=>{
   await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();await using var tx=await sql.BeginTransactionAsync();
   await sql.ExecuteAsync("SET LOCAL statement_timeout='10s'; UPDATE revision_probe SET value=1 WHERE id=@id",new{id},tx);
   if(Interlocked.Increment(ref ready)==8)release.SetResult();await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
   await tx.CommitAsync();
  });
  await Task.WhenAll(writers);Assert.Equal(before+8,await Revision(reader));Assert.Equal(8,await reader.ExecuteScalarAsync<int>("SELECT sum(value) FROM revision_probe"));
 });
}
