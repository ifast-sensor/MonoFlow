using Microsoft.Extensions.Diagnostics.HealthChecks;
using MonoFlow.Infrastructure;
using Npgsql;

namespace MonoFlow.Web;

// Readiness is separate from process liveness. Never return connection strings or paths over HTTP.
public sealed class ApplicationReadinessCheck(Database database,LocalFileStorage files):IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,CancellationToken cancellationToken=default)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await database.CheckSchemaAsync(timeout.Token);
        }
        catch(Exception ex)when(ex is NpgsqlException or OperationCanceledException or InvalidOperationException)
        {return HealthCheckResult.Unhealthy("Database unavailable.");}
        try
        {
            Directory.CreateDirectory(files.Root);
            await using var probe=new FileStream(Path.Combine(files.Root,".ready-"+Guid.NewGuid().ToString("N")),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
            probe.WriteByte(1);probe.Flush();probe.Position=0;
            if(probe.ReadByte()!=1)return HealthCheckResult.Unhealthy("File storage unavailable.");
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException)
        {return HealthCheckResult.Unhealthy("File storage unavailable.");}
        return HealthCheckResult.Healthy();
    }
}
