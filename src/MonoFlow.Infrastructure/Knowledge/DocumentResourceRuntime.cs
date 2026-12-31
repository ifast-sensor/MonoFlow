using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// One instance shared by background extraction, conversation reads and page rendering.
public sealed class DocumentResourceRuntime:IDocumentResourceRuntime
{
 public static DocumentResourceHardware DetectHardware()=>new(Environment.ProcessorCount,GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
 public DocumentResourceHardware Hardware{get;}
 public DocumentResourcePolicy Configured{get;}
 public DocumentResourcePolicy Effective{get;}
 readonly UserFairWorkGate processes;
 readonly UserFairWorkGate office=new(1);
 public DocumentResourceRuntime(DocumentResourcePolicy? configured=null,DocumentResourceHardware? hardware=null)
 {
  Hardware=hardware??DetectHardware();Configured=configured??DocumentResourcePolicy.Recommend(Hardware);Configured.Validate();Effective=Configured.Effective(Hardware);
  processes=new(Effective.PdfProcesses);
 }
 public WorkQueueSnapshot PdfStatus=>processes.Snapshot();
 public WorkQueueSnapshot OfficeStatus=>office.Snapshot();
 public Task<IDisposable> EnterPdfAsync(CancellationToken token)=>EnterAsync(processes,token);
 public Task<IDisposable> EnterOfficeAsync(CancellationToken token)=>EnterAsync(office,token);
 static async Task<IDisposable> EnterAsync(UserFairWorkGate gate,CancellationToken token)
 {
  while(true){try{return await gate.EnterAsync(DocumentWorkContext.Current,token);}catch(RuleViolation ex)when(ex.Code=="document_queue_full"&&DocumentWorkContext.Background){await Task.Delay(100,token);}}
 }
}

// Passage cooldown is shared across knowledge and business indexing. Queries bypass it.
public sealed class EmbeddingWorkGate(int backgroundPercent=50,TimeProvider? clock=null)
{
 readonly int percent=backgroundPercent is >=20 and <=100?backgroundPercent:throw new ArgumentOutOfRangeException(nameof(backgroundPercent));
 readonly TimeProvider time=clock??TimeProvider.System;
 readonly UserFairWorkGate gate=new(1);
 public WorkQueueSnapshot WorkStatus=>gate.Snapshot();
 long completedAt;
 TimeSpan cooldown;
 public static TimeSpan RestDuration(TimeSpan active,int percent)
 {
  if(percent is <20 or >100)throw new ArgumentOutOfRangeException(nameof(percent));
  // Keep one rest shorter than the persisted workers' existing deadlines/leases.
  return TimeSpan.FromMilliseconds(Math.Clamp(active.TotalMilliseconds*(100-percent)/percent,0,30000));
 }
 public async Task<IDisposable> EnterAsync(bool query,CancellationToken token=default)
 {
  var user=DocumentWorkContext.Current;
  while(true)
  {
    IDisposable slot;
    try{slot=await gate.EnterAsync(user,token,query);}catch(RuleViolation ex)when(ex.Code=="document_queue_full"&&!query){await Task.Delay(100,token);continue;}
    var remaining=cooldown-time.GetElapsedTime(completedAt);
    if(query||remaining<=TimeSpan.Zero)return new Lease(this,slot,query,time.GetTimestamp());
    slot.Dispose();await Task.Delay(25,token);
  }
 }
 sealed class Lease(EmbeddingWorkGate owner,IDisposable slot,bool query,long started):IDisposable
 {
  int released;
  public void Dispose()
  {
   if(Interlocked.Exchange(ref released,1)!=0)return;
   if(!query){owner.cooldown=RestDuration(owner.time.GetElapsedTime(started),owner.percent);owner.completedAt=owner.time.GetTimestamp();}
   slot.Dispose();
  }
 }
}
