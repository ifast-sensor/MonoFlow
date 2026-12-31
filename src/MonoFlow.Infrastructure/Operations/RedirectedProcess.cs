using System.Diagnostics;

namespace MonoFlow.Infrastructure;

// Direct access to StandardOutput/Error transfers ownership of both readers to us.
internal sealed class RedirectedProcess : IAsyncDisposable
{
 readonly Process child;
 RedirectedProcess(Process child)=>this.child=child;
 public static RedirectedProcess? Start(ProcessStartInfo start)
 {
  start.UseShellExecute=false;
  start.RedirectStandardOutput=start.RedirectStandardError=true;
  return Process.Start(start) is { } child ? new(child) : null;
 }

 public StreamReader StandardOutput=>child.StandardOutput;
 public StreamReader StandardError=>child.StandardError;
 public int ExitCode=>child.ExitCode;
 public Task WaitForExitAsync(CancellationToken token)=>child.WaitForExitAsync(token);

 public async Task<(string Output,string Error)> ReadToEndAsync(CancellationToken token)
 {
  var output=StandardOutput.ReadToEndAsync(token);
  var error=StandardError.ReadToEndAsync(token);
  await WaitForExitAsync(token);
  return (await output,await error);
 }

 public async ValueTask DisposeAsync()
 {
  using(child)
  using(StandardOutput)
  using(StandardError)
  {
   try{
    if(!child.HasExited){child.Kill(entireProcessTree:true);await child.WaitForExitAsync();}
   }catch(InvalidOperationException)when(child.HasExited){}
  }
 }
}
