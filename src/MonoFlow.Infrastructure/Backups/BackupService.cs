using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Npgsql;
namespace MonoFlow.Infrastructure;

public sealed partial class BackupService(Database database, LocalFileStorage storage)
{
    public async Task<string> CreateExclusiveAsync(string parent,string connectionString)
    {
        await using var lease=await BackupOperationLease.TryAcquireAsync(connectionString)
            ??throw new InvalidOperationException("Another backup or restore is running.");
        return await CreateAsync(parent,connectionString);
    }
    public async Task<string> CreateAsync(string parent, string connectionString)
    {
        using var operation=database.EnterOperation();
        var destination=Path.Combine(Path.GetFullPath(parent),"monoflow-"+DateTime.UtcNow.ToString("yyyyMMddTHHmmss")+"-"+Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(destination);Directory.CreateDirectory(Path.Combine(destination,"files"));
        await using var connection=await database.Source.OpenConnectionAsync();await using var tx=await connection.BeginTransactionAsync();
        // 共享模式：与每个业务事务同侧，只排开迁移/恢复/文件整理这些独占者。一致性由导出的快照本身保证，
        // 物理文件只增不改，删除权始终在独占锁一侧。
        await connection.ExecuteAsync("SET LOCAL lock_timeout='30s';SELECT pg_advisory_xact_lock_shared(723628152)",transaction:tx,commandTimeout:35);
        var snapshot=await connection.ExecuteScalarAsync<string>("SELECT pg_export_snapshot()",transaction:tx);
        var dump=Path.Combine(destination,"database.dump");
        await PgTool.RunAsync("pg_dump",connectionString,["--format=custom","--no-owner","--no-acl","--snapshot="+snapshot,"--file="+dump]);
        var files=(await connection.QueryAsync<FileRow>("SELECT id AS file_key,sha256 FROM stored_files",transaction:tx)).ToList();
        foreach(var file in files)
        {
            await CopyVerifiedAsync(storage.PathFor(file.FileKey),Path.Combine(destination,"files",file.FileKey.ToString("N")+".bin"),file.Sha256);
        }
        var databaseBytes=await connection.ExecuteScalarAsync<long>("SELECT pg_database_size(current_database())",transaction:tx);
        var manifest=new {schemaVersion=2,databaseBytes,databaseSha256=await HashAsync(dump),files=files.Select(f=>new{key=f.FileKey,sha256=f.Sha256}).ToArray()};
        await File.WriteAllTextAsync(Path.Combine(destination,"manifest.json"),JsonSerializer.Serialize(manifest,new JsonSerializerOptions{WriteIndented=true}));
        await tx.CommitAsync();return destination;
    }
    public async Task<string> RestoreIsolatedAsync(string bundle,string adminConnectionString)
    {
        var root=Path.GetFullPath(bundle);using var manifest=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root,"manifest.json")));
        if(manifest.RootElement.GetProperty("schemaVersion").GetInt32()!=2)throw new InvalidOperationException("Unsupported backup format");
        var dump=Path.Combine(root,"database.dump");
        if(await HashAsync(dump)!=manifest.RootElement.GetProperty("databaseSha256").GetString())throw new InvalidOperationException("Database checksum mismatch");
        var restoreRoot=Path.Combine(Path.GetDirectoryName(root)!,"restore-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(restoreRoot);
        foreach(var f in manifest.RootElement.GetProperty("files").EnumerateArray())
        {
            var key=f.GetProperty("key").GetGuid();
            await CopyVerifiedAsync(Path.Combine(root,"files",key.ToString("N")+".bin"),Path.Combine(restoreRoot,key.ToString("N")+".bin"),f.GetProperty("sha256").GetString()!);
        }
        var name="monoflow_restore_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(adminConnectionString);await admin.OpenAsync();await admin.ExecuteAsync("CREATE DATABASE "+name);
        var restored=new NpgsqlConnectionStringBuilder(adminConnectionString){Database=name}.ConnectionString;
        await PgTool.RunAsync("pg_restore",restored,["--exit-on-error","--single-transaction","--no-owner","--no-acl","--dbname="+name,dump]);
        // Verify the restored DB references, not only the archive manifest.
        await using var c=new NpgsqlConnection(restored);await c.OpenAsync();
        DatabaseMigrator.ValidateAppliedMigrations(await c.QueryAsync<string>("SELECT scriptname FROM public.schemaversions",commandTimeout:5));
        foreach(var f in await c.QueryAsync<FileRow>("SELECT id AS file_key,sha256 FROM stored_files"))
            if(await HashAsync(Path.Combine(restoreRoot,f.FileKey.ToString("N")+".bin"))!=f.Sha256)throw new InvalidOperationException("Restored file mismatch");
        await c.ExecuteAsync("UPDATE model_endpoints SET active_version_id=NULL");
        // A snapshot includes the job creating it. Its process cannot survive an isolated restore.
        foreach(var table in new[]{"backup_sets","restore_drills"})
            await c.ExecuteAsync($"UPDATE {table} SET state='failed',error_code='interrupted_by_restore',completed_at=now() WHERE state='running'");
        await File.WriteAllTextAsync(Path.Combine(restoreRoot,"restore-result.json"),JsonSerializer.Serialize(new{database=name,filesRoot=restoreRoot}));
        return $"数据库：{name}；文件目录：{restoreRoot}";
    }
    private static async Task<string> HashAsync(string path)
    {
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,81920,FileOptions.Asynchronous|FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }
    private static async Task CopyVerifiedAsync(string source,string destination,string expected)
    {
        await using(var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,81920,FileOptions.Asynchronous|FileOptions.SequentialScan))
        await using(var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,FileOptions.Asynchronous|FileOptions.SequentialScan))
            await input.CopyToAsync(output);
        if(await HashAsync(destination)!=expected)throw new InvalidOperationException("File checksum mismatch: "+Path.GetFileName(source));
    }
    private sealed class FileRow { public Guid FileKey{get;set;} public string Sha256{get;set;}=""; }
}
internal static class PgTool
{
    public static async Task CheckAsync(string tool,CancellationToken token)
    {
        var start=new ProcessStartInfo(tool);start.ArgumentList.Add("--version");
        await using var process=RedirectedProcess.Start(start)??throw new InvalidOperationException("Could not start "+tool);
        await process.ReadToEndAsync(token);
        if(process.ExitCode!=0)throw new InvalidOperationException(tool+" is unavailable");
    }
    public static async Task<string> RunAsync(string tool,string connectionString,IEnumerable<string> arguments,CancellationToken token=default,TimeSpan? maximumDuration=null)
    {
        var cs=new NpgsqlConnectionStringBuilder(connectionString);
        var process=new ProcessStartInfo(tool);
        foreach(var arg in arguments)process.ArgumentList.Add(arg);
        process.Environment["PGHOST"]=cs.Host;process.Environment["PGPORT"]=cs.Port.ToString();process.Environment["PGDATABASE"]=cs.Database;process.Environment["PGUSER"]=cs.Username;process.Environment["PGPASSWORD"]=cs.Password??"";
        await using var child=RedirectedProcess.Start(process)??throw new InvalidOperationException("Could not start "+tool);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(maximumDuration??TimeSpan.FromMinutes(5));
        var (output,error)=await child.ReadToEndAsync(timeout.Token);
        if(child.ExitCode!=0)throw new InvalidOperationException(tool+" failed: "+error);
        return output;
    }
}
