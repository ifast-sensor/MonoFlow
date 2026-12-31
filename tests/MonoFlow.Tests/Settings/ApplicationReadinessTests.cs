using Dapper;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ApplicationReadinessTests
{
    [PostgreSqlFact]
    public Task Readiness_requires_current_schema_and_writable_storage()=>DbUpMigrationTests.InEmptyDatabase(async cs=>
    {
        var root=Directory.CreateTempSubdirectory("monoflow-ready-").FullName;
        try
        {
            var files=new LocalFileStorage(Path.Combine(root,"files"));await using var db=new Database(cs,files);
            var check=new ApplicationReadinessCheck(db,files);var context=new HealthCheckContext();
            Assert.Equal(HealthStatus.Unhealthy,(await check.CheckHealthAsync(context)).Status);
            await db.MigrateAsync();Assert.Equal(HealthStatus.Healthy,(await check.CheckHealthAsync(context)).Status);
            Assert.Empty(Directory.GetFiles(files.Root));
            await using var sql=new NpgsqlConnection(cs);
            await sql.ExecuteAsync("DELETE FROM schemaversions WHERE scriptname=(SELECT max(scriptname) FROM schemaversions)");
            Assert.Equal(HealthStatus.Unhealthy,(await check.CheckHealthAsync(context)).Status);
            var blocked=Path.Combine(root,"blocked");await File.WriteAllTextAsync(blocked,"not a directory");
            // Restore the journal only: rerunning an already-applied migration is not a repair.
            var latest=typeof(Database).Assembly.GetManifestResourceNames().Where(n=>n.Contains(".Migrations.")&&n.EndsWith(".sql")).OrderBy(n=>n,StringComparer.Ordinal).Last();
            await sql.ExecuteAsync("INSERT INTO schemaversions(scriptname,applied) VALUES(@latest,now())",new{latest});
            Assert.Equal(HealthStatus.Unhealthy,(await new ApplicationReadinessCheck(db,new LocalFileStorage(blocked)).CheckHealthAsync(context)).Status);
        }
        finally{Directory.Delete(root,true);}
    });
}
