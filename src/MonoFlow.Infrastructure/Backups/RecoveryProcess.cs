using System.Diagnostics;

namespace MonoFlow.Infrastructure;

internal static class RecoveryProcess
{
 internal static async Task<string> RunAsync(string executable,IEnumerable<string> arguments,CancellationToken token,TimeSpan? duration=null,IReadOnlyDictionary<string,string>? environment=null,string? directory=null)
 {
  var start=new ProcessStartInfo(executable){WorkingDirectory=directory??AppContext.BaseDirectory};
  foreach(var argument in arguments)start.ArgumentList.Add(argument);
  if(environment is not null)foreach(var pair in environment)start.Environment[pair.Key]=pair.Value;
  await using var process=RedirectedProcess.Start(start)??throw new InvalidOperationException("Recovery process could not start.");
  using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(duration??TimeSpan.FromSeconds(30));
  var (result,error)=await process.ReadToEndAsync(timeout.Token);
  if(process.ExitCode!=0)throw new InvalidOperationException(Path.GetFileName(executable)+" failed: "+error);
  return result.Trim();
 }
}
