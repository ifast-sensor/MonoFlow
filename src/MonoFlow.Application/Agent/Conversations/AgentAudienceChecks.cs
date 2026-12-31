using System.Runtime.CompilerServices;
namespace MonoFlow.Application;

// One in-flight common audience check per database/revision/key, shared by viewers.
// Bounded, database-owned lifetime; failed checks are never retained as a successful verdict.
internal sealed class AgentAudienceChecks
{
 static readonly ConditionalWeakTable<IUnitOfWork,AgentAudienceChecks> databases=new();
 internal static AgentAudienceChecks For(IUnitOfWork database)=>databases.GetValue(database,_=>new());
 readonly object gate=new();
 sealed record Check(Lazy<Task<bool>> Value,long Created);
 readonly Dictionary<string,Check> checks=[];
 internal async Task<bool> CheckAsync(string key,Func<Task<bool>> check)
 {
  Check entry;
  lock(gate)
  {
   if(!checks.TryGetValue(key,out entry!)||Environment.TickCount64-entry.Created>=15000)
   {
    if(checks.Count>=256)checks.Clear();
    checks[key]=entry=new(new(check),Environment.TickCount64);
   }
  }
  try{return await entry.Value.Value;}
  catch{lock(gate){if(checks.TryGetValue(key,out var current)&&ReferenceEquals(current,entry))checks.Remove(key);}throw;}
 }
}
