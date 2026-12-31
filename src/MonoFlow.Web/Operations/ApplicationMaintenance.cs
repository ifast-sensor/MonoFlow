using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Components.Server.Circuits;
using MonoFlow.Infrastructure;

namespace MonoFlow.Web;

public sealed class ApplicationMaintenance(string path,IServiceProvider services,ILogger<ApplicationMaintenance> logger):BackgroundService
{
 readonly OperationGate operations=new();
 readonly Guid? startupJob=RecoveryStateStore.ReadMaintenance(path) is {Phase:"starting"} state?state.JobId:null;
 bool quiesced;
 public bool Active=>operations.IsClosed||RecoveryStateStore.ReadMaintenance(path) is not null;
 public IDisposable Enter()
 {
  if(Active)throw new MonoFlow.Domain.RuleViolation("系统正在维护，请稍后重试。");
  return operations.Enter();
 }
 public async Task WaitUntilReadyAsync(CancellationToken token)
 {while(Active)await Task.Delay(250,token);}
 protected override async Task ExecuteAsync(CancellationToken token)
 {
  while(!token.IsCancellationRequested)
  {
   var state=RecoveryStateStore.ReadMaintenance(path);
   if(state is not null&&!(state.Phase=="starting"&&state.JobId==startupJob))
   {
    try{using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromMinutes(2));await EnterAsync(timeout.Token);}
    catch(Exception e)when(e is not OutOfMemoryException){logger.LogError(e,"Maintenance drain failed; recovery must not proceed.");}
    return; // A drained host is never revived. The recovery worker restarts it.
   }
   await Task.Delay(250,token);
  }
 }
 internal async Task EnterAsync(CancellationToken token)
 {
  var requests=operations.CloseAndDrainAsync(token);
  var workers=services.GetServices<IHostedService>().OfType<BusinessWorker>().ToArray();
  var stopping=workers.Select(w=>w.QuiesceAsync(token)).ToArray();
  var agent=services.GetRequiredService<AgentRunService>().QuiesceAsync(token);
  await Task.WhenAll(stopping.Append(agent).Append(requests));
  await services.GetRequiredService<Database>().QuiesceAsync(token);
  Volatile.Write(ref quiesced,true);
 }
 public async Task InvokeAsync(HttpContext context,RequestDelegate next)
 {
  var state=RecoveryStateStore.ReadMaintenance(path);
  if(context.Request.Path=="/internal/recovery-status")
  {
   if(state is null||!Authorized(context,state)){context.Response.StatusCode=404;return;}
   var ready=false;
   if(state.Phase=="starting"&&state.JobId==startupJob&&!operations.IsClosed)
   {
    var health=await services.GetRequiredService<ApplicationReadinessCheck>().CheckHealthAsync(new(),context.RequestAborted);
    ready=health.Status==Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy;
   }
   context.Response.Headers.CacheControl="no-store";
   await context.Response.WriteAsJsonAsync(new{pid=Environment.ProcessId,quiesced=Volatile.Read(ref quiesced),ready});return;
  }
  if(context.Request.Path=="/service-status")
  {context.Response.Headers.CacheControl="no-store";await context.Response.WriteAsJsonAsync(new{maintenance=Active});return;}
  if(Active){await RespondAsync(context);return;}
  // A WebSocket lasts for the entire circuit; its individual activities are tracked below.
  if(context.Request.Path.StartsWithSegments("/_blazor")){await next(context);return;}
  IDisposable lease;
  try{lease=Enter();}catch(MonoFlow.Domain.RuleViolation){await RespondAsync(context);return;}
  using(lease)await next(context);
 }
 internal static bool Authorized(HttpContext context,RecoveryMaintenance state)
 {
  var received=context.Request.Headers["X-MonoFlow-Recovery"].ToString();
  return state.Token.Length==64&&received.Length==64&&context.Connection.RemoteIpAddress is { } ip&&IPAddress.IsLoopback(ip)
   &&CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(received),System.Text.Encoding.ASCII.GetBytes(state.Token));
 }
 internal static async Task RespondAsync(HttpContext context)
 {
  context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Robots-Tag"]="noindex";
  if(HttpMethods.IsGet(context.Request.Method)&&context.Request.GetTypedHeaders().Accept?.Any(a=>a.MediaType=="text/html")==true)
  {context.Response.ContentType="text/html; charset=utf-8";await context.Response.WriteAsync(Page);}
  else{context.Response.StatusCode=503;context.Response.Headers.RetryAfter="10";}
 }
 public static async Task RunMaintenanceOnlyAsync(string[] args,string path)
 {
  var builder=WebApplication.CreateBuilder(args);var app=builder.Build();
  app.Run(async context=>
  {
   var state=RecoveryStateStore.ReadMaintenance(path);
   context.Response.Headers.CacheControl="no-store";
   if(context.Request.Path=="/internal/recovery-status")
   {
    if(state is not null&&Authorized(context,state))await context.Response.WriteAsJsonAsync(new{pid=Environment.ProcessId,quiesced=true,ready=false});
    else context.Response.StatusCode=404;
   }
   else if(context.Request.Path=="/service-status")await context.Response.WriteAsJsonAsync(new{maintenance=true});
   else await RespondAsync(context);
  });
  await app.RunAsync();
 }
 const string Page="""
 <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>系统维护 · MonoFlow</title>
 <style>body{margin:0;min-height:100vh;display:grid;place-items:center;background:#f5f7fa;color:#1d2939;font:16px/1.8 system-ui,sans-serif}main{max-width:34rem;padding:2rem}h1{font-size:1.5rem}p{color:#475467}</style>
 <main><h1>系统维护中</h1><p>请稍后访问，维护完成后将自动刷新。</p><p lang="en">System maintenance in progress. This page will refresh when the system is available.</p><button onclick="location.reload()">刷新 / Refresh</button></main>
 <script>setInterval(async()=>{try{const r=await fetch('/service-status',{cache:'no-store'});if(r.ok&&!(await r.json()).maintenance)location.reload()}catch{}},5000)</script></html>
 """;
}

// Wrap only business workers, never Kestrel or the maintenance listener. Stop is one-way.
public sealed class BusinessWorker(BackgroundService worker,ApplicationMaintenance maintenance):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken token)
 {
  await maintenance.WaitUntilReadyAsync(token);await worker.StartAsync(token);
  if(worker.ExecuteTask is not null)await worker.ExecuteTask;
 }
 public async Task QuiesceAsync(CancellationToken token)
 {
  var outer=base.StopAsync(token);await worker.StopAsync(token);
  if(worker.ExecuteTask is not null)
   try{await worker.ExecuteTask.WaitAsync(token);}catch(OperationCanceledException)when(worker.ExecuteTask.IsCompleted&&!token.IsCancellationRequested){}
  await outer;token.ThrowIfCancellationRequested();
 }
 public override async Task StopAsync(CancellationToken token){await base.StopAsync(token);await worker.StopAsync(token);}
 public override void Dispose(){worker.Dispose();base.Dispose();}
}

public sealed class MaintenanceCircuitHandler(ApplicationMaintenance maintenance):CircuitHandler
{
 public override Func<CircuitInboundActivityContext,Task> CreateInboundActivityHandler(Func<CircuitInboundActivityContext,Task> next)
  =>async context=>{using var operation=maintenance.Enter();await next(context);};
}
