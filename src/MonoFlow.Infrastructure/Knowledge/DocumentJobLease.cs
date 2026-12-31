namespace MonoFlow.Infrastructure;

// Queueing for CPU must not expire a persisted job. Renew only while its original revision/lease is current.
public static class DocumentJobLease
{
 public static async Task RunAsync(Func<CancellationToken,Task> work,Func<Task<bool>> renew,CancellationToken token,TimeSpan? interval=null)
 {
  using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);var lost=0;
  async Task Monitor()
  {
   try{while(true){await Task.Delay(interval??TimeSpan.FromSeconds(30),stop.Token);if(!await renew()){Interlocked.Exchange(ref lost,1);stop.Cancel();return;}}}
   catch(OperationCanceledException)when(stop.IsCancellationRequested){}
   catch{Interlocked.Exchange(ref lost,1);stop.Cancel();}
  }
  var monitor=Monitor();
  try{await work(stop.Token);}
  catch(OperationCanceledException)when(Volatile.Read(ref lost)!=0&&!token.IsCancellationRequested){}
  finally{stop.Cancel();await monitor;}
  token.ThrowIfCancellationRequested();
 }
}
