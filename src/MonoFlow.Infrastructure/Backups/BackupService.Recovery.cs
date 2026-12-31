using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace MonoFlow.Infrastructure;

public sealed partial class BackupService
{
    // Recovery prepares a new database and file root. Switching a running installation is an operator action.
    // Unlike a drill, this preserves model configuration and creates business objects as the runtime role.
    public static async Task<string> RestoreForRecoveryAsync(string bundle,string outputDirectory,string adminConnection,string runtimeConnection,CancellationToken token=default,bool prepareOnly=false)
    {
        var (adminSettings,runtimeSettings)=RecoveryConnections(adminConnection,runtimeConnection);
        var files=await ValidateRecoveryBundleAsync(bundle);
        var root=Path.GetFullPath(bundle);
        var parent=Path.GetFullPath(outputDirectory);
        RejectRecoveryLinks(parent);
        var comparison=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        if(string.Equals(parent,root,comparison)||parent.StartsWith(root+Path.DirectorySeparatorChar,comparison))
            throw new InvalidOperationException("Recovery output must be outside the backup bundle.");
        var name="monoflow_recovery_"+Guid.NewGuid().ToString("N");
        var destination=Path.Combine(parent,name);
        if(OperatingSystem.IsWindows())Directory.CreateDirectory(destination);
        else Directory.CreateDirectory(destination,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        // Keep the generated names for diagnosis if any later step fails; never label partial output as ready.
        var pending=Path.Combine(destination,"recovery-incomplete.json");
        await File.WriteAllTextAsync(pending,JsonSerializer.Serialize(new{database=name,filesRoot=destination}));
        foreach(var file in files)
        {
            token.ThrowIfCancellationRequested();
            await CopyVerifiedAsync(Path.Combine(root,"files",file.Key.ToString("N")+".bin"),Path.Combine(destination,file.Key.ToString("N")+".bin"),file.Value);
        }
        await using var admin=new NpgsqlConnection(adminSettings.ConnectionString);
        await admin.OpenAsync(token);
        if(!await admin.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM pg_roles WHERE rolname=@role AND rolcanlogin AND NOT rolsuper)",new{role=runtimeSettings.Username}))
            throw new InvalidOperationException("Recovery runtime role must already exist, allow login and not be a superuser.");
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(runtimeSettings.Username!);
        await admin.ExecuteAsync($"CREATE DATABASE {name} OWNER {role}");
        adminSettings.Database=name;runtimeSettings.Database=name;
        await using(var restoredAdmin=new NpgsqlConnection(adminSettings.ConnectionString))
            await restoredAdmin.ExecuteAsync("CREATE EXTENSION IF NOT EXISTS vector");
        var dump=Path.Combine(root,"database.dump");
        var toc=Path.Combine(destination,"restore.list");
        try
        {
            var listing=await PgTool.RunAsync("pg_restore",adminSettings.ConnectionString,["--list",dump],token);
            await File.WriteAllTextAsync(toc,RecoveryToc(listing));
            await PgTool.RunAsync("pg_restore",adminSettings.ConnectionString,["--dbname="+name,"--role="+runtimeSettings.Username,"--no-owner","--no-acl","--exit-on-error","--single-transaction","--use-list="+toc,dump],token,TimeSpan.FromHours(4));
        }
        finally{if(File.Exists(toc))File.Delete(toc);}
        var result=Path.Combine(destination,"restore-result.json");
        RecoveryStateStore.Write(result,new RecoveryResult(name,destination,runtimeSettings.Username!,"prepared"));
        // Linux peer authentication requires this verification to run as the application OS account.
        if(!prepareOnly)await VerifyRecoveryResultAsync(bundle,result,runtimeConnection,token);
        return result;
    }

    public sealed record RecoveryResult(string Database,string FilesRoot,string RuntimeRole,string Status);
    public static RecoveryResult ReadRecoveryResult(string result)
    {
        RejectRecoveryLinks(result);
        var value=JsonSerializer.Deserialize<RecoveryResult>(File.ReadAllText(result),RecoveryStateStore.Json)??throw new InvalidDataException("Missing recovery result.");
        if(!Regex.IsMatch(value.Database,@"\Amonoflow_recovery_[a-f0-9]{32}\z")||Path.GetFullPath(value.FilesRoot)!=Path.GetDirectoryName(Path.GetFullPath(result)))
            throw new InvalidDataException("Invalid recovery result.");
        return value;
    }
    public static async Task VerifyRecoveryResultAsync(string bundle,string result,string runtimeConnection,CancellationToken token=default)
    {
        var restored=ReadRecoveryResult(result);
        var files=await ValidateRecoveryBundleAsync(bundle);
        var settings=new NpgsqlConnectionStringBuilder(runtimeConnection){Database=restored.Database};
        if(settings.Username!=restored.RuntimeRole)throw new InvalidOperationException("Recovery runtime role changed.");
        await using var runtime=new NpgsqlConnection(settings.ConnectionString);await runtime.OpenAsync(token);
        DatabaseMigrator.ValidateAppliedMigrations(await runtime.QueryAsync<string>(new CommandDefinition("SELECT scriptname FROM public.schemaversions",cancellationToken:token)));
        var references=(await runtime.QueryAsync<FileRow>(new CommandDefinition("SELECT id AS \"FileKey\",sha256 FROM stored_files",cancellationToken:token))).ToList();
        if(references.Count!=files.Count)throw new InvalidOperationException("Restored file references do not match the manifest.");
        foreach(var file in references)
        {
            token.ThrowIfCancellationRequested();
            if(!files.TryGetValue(file.FileKey,out var hash)||!string.Equals(hash,file.Sha256,StringComparison.OrdinalIgnoreCase)||await HashAsync(Path.Combine(restored.FilesRoot,file.FileKey.ToString("N")+".bin"))!=hash)
                throw new InvalidOperationException("Restored file mismatch.");
        }
        foreach(var table in new[]{"backup_sets","restore_drills"})
            await runtime.ExecuteAsync(new CommandDefinition($"UPDATE {table} SET state='failed',error_code='interrupted_by_restore',completed_at=now() WHERE state='running'",cancellationToken:token));
        RecoveryStateStore.Write(result,restored with{Status="ready_for_manual_switch"});
        File.Delete(Path.Combine(restored.FilesRoot,"recovery-incomplete.json"));
    }

    internal static (NpgsqlConnectionStringBuilder Admin,NpgsqlConnectionStringBuilder Runtime) RecoveryConnections(string adminConnection,string runtimeConnection)
    {
        var admin=new NpgsqlConnectionStringBuilder(adminConnection);
        var runtime=new NpgsqlConnectionStringBuilder(runtimeConnection);
        if(string.IsNullOrWhiteSpace(admin.Host)||string.IsNullOrWhiteSpace(admin.Username)||string.IsNullOrWhiteSpace(runtime.Username)||admin.Username==runtime.Username)
            throw new InvalidOperationException("Use separate administrator and runtime connections.");
        if(admin.Host!=runtime.Host||admin.Port!=runtime.Port)
            throw new InvalidOperationException("Recovery connections must target the same PostgreSQL server.");
        admin.Database="postgres"; // Never connect to the damaged business database.
        return(admin,runtime);
    }

    internal static string RecoveryToc(string listing)=>string.Join('\n',listing.Split('\n').Where(line=>!Regex.IsMatch(line,@" (?:EXTENSION - vector|COMMENT - EXTENSION vector)(?:\s|$)")));

    public static async Task<Dictionary<Guid,string>> ValidateRecoveryBundleAsync(string bundle)
    {
        var root=Path.GetFullPath(bundle);
        RejectRecoveryLinks(root);
        var manifestPath=Path.Combine(root,"manifest.json");RejectRecoveryLinks(manifestPath);
        using var manifest=JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
        if(manifest.RootElement.GetProperty("schemaVersion").GetInt32()!=2)throw new InvalidOperationException("Unsupported backup format");
        var dump=Path.Combine(root,"database.dump");RejectRecoveryLinks(dump);
        if(!string.Equals(await HashAsync(dump),manifest.RootElement.GetProperty("databaseSha256").GetString(),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Database checksum mismatch");
        var files=new Dictionary<Guid,string>();
        foreach(var entry in manifest.RootElement.GetProperty("files").EnumerateArray())
        {
            var key=entry.GetProperty("key").GetGuid();var hash=entry.GetProperty("sha256").GetString()??"";
            if(!Regex.IsMatch(hash,"^[0-9a-fA-F]{64}$")||!files.TryAdd(key,hash.ToUpperInvariant()))throw new InvalidOperationException("Invalid or duplicate file entry.");
            var path=Path.Combine(root,"files",key.ToString("N")+".bin");RejectRecoveryLinks(path);
            if(await HashAsync(path)!=files[key])throw new InvalidOperationException("File checksum mismatch: "+key);
        }
        if(!Directory.Exists(Path.Combine(root,"files")))throw new InvalidOperationException("Missing files directory.");
        RejectRecoveryLinks(Path.Combine(root,"files"));
        return files;
    }

    static void RejectRecoveryLinks(string path)
    {
        for(var current=Path.GetFullPath(path);current is not null;current=Path.GetDirectoryName(current))
            if(Path.Exists(current)&&(File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidOperationException("Recovery paths cannot contain symbolic links or junctions.");
    }
}
