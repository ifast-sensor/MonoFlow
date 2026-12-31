using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Dapper;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Npgsql;
using Xunit;

namespace MonoFlow.Tests;

public sealed class ApplicationStartupTests
{
    [PostgreSqlFact]
    public Task Startup_upgrades_existing_database_and_restarts_without_reapplying_scripts()=>DbUpMigrationTests.InEmptyDatabase(async cs=>
    {
        await BaselineAsync(cs);
        await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        var company=Guid.NewGuid();await sql.ExecuteAsync("INSERT INTO companies VALUES(@company,'Existing company')",new{company});
        string? history=null;
        for(var attempt=0;attempt<2;attempt++)
        {
            await using var host=new StartupHost(cs);
            using var readiness=await host.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.OK,readiness.StatusCode);
            Assert.Equal("Existing company",await sql.ExecuteScalarAsync<string>("SELECT name FROM companies WHERE id=@company",new{company}));
            var expected=DatabaseMigrator.UpgradeScripts().Select(s=>s.Name).Prepend(DatabaseMigrator.PreviousBaseline).ToArray();
            Assert.Equal(expected,(await sql.QueryAsync<string>("SELECT scriptname FROM schemaversions ORDER BY scriptname")).ToArray());
            var current=await sql.ExecuteScalarAsync<string>("SELECT json_agg(t ORDER BY scriptname)::text FROM schemaversions t");
            if(history is not null)Assert.Equal(history,current);
            history=current;
        }
    });

    [PostgreSqlFact]
    public Task Recovery_startup_keeps_maintenance_and_does_not_upgrade_restored_database()=>DbUpMigrationTests.InEmptyDatabase(async cs=>
    {
        await BaselineAsync(cs);
        var state=new RecoveryMaintenance(Guid.NewGuid(),"starting",new string('a',64),0);
        await using var host=new StartupHost(cs,state);
        using var request=new HttpRequestMessage(HttpMethod.Get,"/internal/recovery-status");request.Headers.Add("X-MonoFlow-Recovery",state.Token);
        using var response=await host.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        Assert.Contains("\"ready\":false",await response.Content.ReadAsStringAsync());
        using var readiness=await host.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable,readiness.StatusCode);
        await using var sql=new NpgsqlConnection(cs);
        Assert.Equal(DatabaseMigrator.PreviousBaseline,await sql.QuerySingleAsync<string>("SELECT scriptname FROM schemaversions"));
        Assert.False(await sql.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_name='model_endpoint_versions' AND column_name='reasoning_effort')"));
    });

    [PostgreSqlFact]
    public Task Startup_refuses_unknown_migration_before_applying_pending_scripts()=>DbUpMigrationTests.InEmptyDatabase(async cs=>
    {
        await BaselineAsync(cs);
        await using var sql=new NpgsqlConnection(cs);
        await sql.ExecuteAsync("INSERT INTO schemaversions(scriptname,applied) VALUES('unknown.sql',now())");
        await using var host=new StartupHost(cs);
        await host.WaitForExitAsync();
        Assert.NotEqual(0,host.ExitCode);
        Assert.Contains("数据库包含当前程序不认识的迁移",host.Output);
        Assert.Equal(2,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM schemaversions"));
        Assert.False(await sql.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_name='model_endpoint_versions' AND column_name='reasoning_effort')"));
    });

    static async Task BaselineAsync(string cs)
    {
        await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
    }

    sealed class StartupHost:IAsyncDisposable
    {
        readonly DirectoryInfo root=Directory.CreateTempSubdirectory("monoflow-startup-");
        readonly Process process;
        readonly HttpClient client=new(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){Timeout=TimeSpan.FromSeconds(10)};
        readonly ConcurrentQueue<string> output=new();
        readonly TaskCompletionSource<Uri> listening=new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly Task exited;
        public string Output=>string.Join(Environment.NewLine,output);
        public int ExitCode=>process.ExitCode;
        public StartupHost(string cs,RecoveryMaintenance? recovery=null)
        {
            var start=new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")??"dotnet")
            {WorkingDirectory=root.FullName,RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
            foreach(var key in start.Environment.Keys.Where(k=>new[]{"ConnectionStrings__","Storage__","Security__","Knowledge__","Backup__","Recovery__"}.Any(p=>k.StartsWith(p,StringComparison.OrdinalIgnoreCase))).ToArray())
                start.Environment.Remove(key);
            start.ArgumentList.Add(typeof(ApplicationMaintenance).Assembly.Location);
            start.ArgumentList.Add("--urls");start.ArgumentList.Add("http://127.0.0.1:0");
            start.Environment["DOTNET_ENVIRONMENT"]="Production";start.Environment["ASPNETCORE_ENVIRONMENT"]="Production";
            start.Environment["ConnectionStrings__MonoFlow"]=cs;
            foreach(var key in new[]{"Storage__Root","Security__CookieKeyRing","Security__ModelKeyRing","Backup__Directory"})
                start.Environment[key]=Path.Combine(root.FullName,key);
            var store=new RecoveryStateStore(Directory.CreateDirectory(Path.Combine(root.FullName,"recovery")).FullName);
            if(recovery is not null)store.Maintain(recovery);
            start.Environment["Recovery__MaintenancePath"]=store.MaintenancePath;
            process=new Process{StartInfo=start};
            process.OutputDataReceived+=(_,e)=>Read(e.Data);process.ErrorDataReceived+=(_,e)=>Read(e.Data);
            process.Start();process.BeginOutputReadLine();process.BeginErrorReadLine();exited=process.WaitForExitAsync();
            client.DefaultRequestHeaders.Add("X-Forwarded-Proto","https");
        }
        void Read(string? line)
        {
            if(line is null)return;output.Enqueue(line);
            const string marker="Now listening on: ";var index=line.IndexOf(marker,StringComparison.Ordinal);
            if(index>=0&&Uri.TryCreate(line[(index+marker.Length)..].Trim(),UriKind.Absolute,out var uri))listening.TrySetResult(uri);
        }
        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            await Task.WhenAny(listening.Task,exited).WaitAsync(TimeSpan.FromSeconds(45));
            Assert.True(listening.Task.IsCompletedSuccessfully,Output);
            client.BaseAddress??=await listening.Task;
            return await client.SendAsync(request);
        }
        public async Task<HttpResponseMessage> GetAsync(string path)
        {using var request=new HttpRequestMessage(HttpMethod.Get,path);return await SendAsync(request);}
        public Task WaitForExitAsync()=>exited.WaitAsync(TimeSpan.FromSeconds(45));
        public async ValueTask DisposeAsync()
        {
            if(!process.HasExited)process.Kill(entireProcessTree:true);
            await exited.WaitAsync(TimeSpan.FromSeconds(10));process.Dispose();client.Dispose();root.Delete(true);
        }
    }
}
