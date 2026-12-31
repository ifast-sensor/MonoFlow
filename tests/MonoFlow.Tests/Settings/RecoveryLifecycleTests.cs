using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class RecoveryLifecycleTests
{
 [Fact]public async Task Drain_closes_admission_and_waits_for_every_existing_operation()
 {
  var gate=new OperationGate();var first=gate.Enter();var second=gate.Enter();
  var drained=gate.CloseAndDrainAsync();Assert.False(drained.IsCompleted);
  Assert.Throws<RuleViolation>(()=>gate.Enter());first.Dispose();Assert.False(drained.IsCompleted);
  second.Dispose();second.Dispose();await drained.WaitAsync(TimeSpan.FromSeconds(2));Assert.Throws<RuleViolation>(()=>gate.Enter());
 }
 [Fact]public async Task Drain_timeout_does_not_reopen_admission_or_claim_completion()
 {
  var gate=new OperationGate();using var lease=gate.Enter();using var timeout=new CancellationTokenSource();
  var drain=gate.CloseAndDrainAsync(timeout.Token);timeout.Cancel();
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>drain);Assert.True(gate.IsClosed);
  Assert.False(gate.CloseAndDrainAsync().IsCompleted);
 }
 [Fact]public async Task Intentional_lock_release_is_idempotent_and_does_not_signal_lock_loss()
 {
  var releases=0;var lost=false;var instance=new ApplicationInstanceLock(_=>Task.FromResult(true),()=>{releases++;return ValueTask.CompletedTask;});
  var monitor=instance.MonitorAsync(()=>lost=true,default);
  await instance.DisposeAsync();await instance.DisposeAsync();await monitor;
  Assert.Equal(1,releases);Assert.False(lost);Assert.False(instance.IsHeld);
 }
 [Fact]public void Corrupt_or_incomplete_state_keeps_maintenance_enabled()
 {
  var root=Directory.CreateTempSubdirectory();var path=Path.Combine(root.FullName,"maintenance.json");
  try
  {
   Assert.Null(RecoveryStateStore.ReadMaintenance(path));
   foreach(var value in new[]{"{","null","{}","{\"jobId\":\""+Guid.NewGuid()+"\",\"phase\":\"starting\",\"token\":null}"})
   {File.WriteAllText(path,value);Assert.Equal("failed",RecoveryStateStore.ReadMaintenance(path)!.Phase);}
  }
  finally{root.Delete(true);}
 }
 [Fact]public async Task Web_keeps_maintenance_alive_and_only_acknowledges_after_worker_and_requests_finish()
 {
  var root=Directory.CreateTempSubdirectory();var store=new RecoveryStateStore(root.FullName);var work=new SlowWorker();
  var services=new ServiceCollection().AddLogging();
  services.AddSingleton(new Database("Host=127.0.0.1;Port=1;Database=unused;Username=unused"));
  services.AddSingleton<AgentRunService>();
  services.AddSingleton(sp=>new ApplicationMaintenance(store.MaintenancePath,sp,sp.GetRequiredService<ILogger<ApplicationMaintenance>>()));
  services.AddSingleton<IHostedService>(sp=>new BusinessWorker(work,sp.GetRequiredService<ApplicationMaintenance>()));
  await using var provider=services.BuildServiceProvider();var maintenance=provider.GetRequiredService<ApplicationMaintenance>();
  var worker=provider.GetRequiredService<IHostedService>();
  try
  {
   await worker.StartAsync(default);await work.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
   var request=maintenance.Enter();
   var state=new RecoveryMaintenance(Guid.NewGuid(),"draining",new string('a',64),0);store.Maintain(state);
   await maintenance.StartAsync(default);await work.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
   Assert.Throws<RuleViolation>(()=>maintenance.Enter());
   var publicPage=new DefaultHttpContext();publicPage.Request.Method="GET";publicPage.Request.Headers.Accept="text/html";publicPage.Response.Body=new MemoryStream();
   await maintenance.InvokeAsync(publicPage,_=>throw new Exception("Business middleware must not run"));
   Assert.Equal(200,publicPage.Response.StatusCode);Assert.Contains("no-store",publicPage.Response.Headers.CacheControl.ToString());
   Assert.Contains("系统维护中",System.Text.Encoding.UTF8.GetString(((MemoryStream)publicPage.Response.Body).ToArray()));
   Assert.False((await Status(maintenance,state)).GetProperty("quiesced").GetBoolean());
   work.Release.TrySetResult();await work.ExecuteTask!;
   Assert.False((await Status(maintenance,state)).GetProperty("quiesced").GetBoolean());
   request.Dispose();
   await maintenance.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(3));
   Assert.True((await Status(maintenance,state)).GetProperty("quiesced").GetBoolean());
   var post=new DefaultHttpContext();post.Request.Method="POST";await maintenance.InvokeAsync(post,_=>throw new Exception());Assert.Equal(503,post.Response.StatusCode);
   var anonymous=new DefaultHttpContext();anonymous.Request.Path="/internal/recovery-status";await maintenance.InvokeAsync(anonymous,_=>throw new Exception());Assert.Equal(404,anonymous.Response.StatusCode);
   // Even removing a marker cannot revive the old host or its disposed data source.
   store.CompleteMaintenance(state.JobId);Assert.True(maintenance.Active);
  }
  finally{work.Release.TrySetResult();await maintenance.StopAsync(default);await worker.StopAsync(default);root.Delete(true);}
 }
 static async Task<JsonElement> Status(ApplicationMaintenance maintenance,RecoveryMaintenance state)
 {
  var context=new DefaultHttpContext();context.Request.Path="/internal/recovery-status";context.Request.Headers["X-MonoFlow-Recovery"]=state.Token;
  context.Connection.RemoteIpAddress=IPAddress.Loopback;context.Response.Body=new MemoryStream();
  await maintenance.InvokeAsync(context,_=>throw new Exception());context.Response.Body.Position=0;
  using var document=await JsonDocument.ParseAsync(context.Response.Body);return document.RootElement.Clone();
 }
 sealed class SlowWorker:BackgroundService
 {
  public TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously),Canceled=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
  protected override async Task ExecuteAsync(CancellationToken token)
  {Entered.TrySetResult();using var registration=token.Register(()=>Canceled.TrySetResult());await Release.Task;}
 }
}
