using MonoFlow.Domain;
namespace MonoFlow.Web;

public static class AgentProcessingTime
{
 internal static AgentProgressEvent? TerminalEvent(IEnumerable<AgentProgressEvent> steps) =>
  steps.Where(e=>e.Kind is "completed" or "failed").MaxBy(e=>e.Sequence);

 public static TimeSpan? Elapsed(IReadOnlyList<AgentTurn> turns,IEnumerable<AgentProgressEvent> events,DateTime now)
 {
  var timeline=events.ToLookup(e=>e.TurnId);
  var total=TimeSpan.Zero;
  foreach(var turn in turns.Where(t=>t.InvokeAgent))
  {
   var steps=timeline[turn.Id].OrderBy(e=>e.Sequence).ToArray();
   // Keep the same persisted origin before and after the first progress event arrives.
   // Each continuation has its own origin, so time spent waiting for the user is excluded.
   var start=turn.CreatedAt!=default?turn.CreatedAt:steps.FirstOrDefault(e=>e.Kind=="started")?.CreatedAt??default;
   var end=TerminalEvent(steps)?.CreatedAt;
   if(end is null&&turn.State=="running")end=now;
   // Older or externally interrupted turns may have no recorded finish time.
   if(start==default||end is null)return null;
   if(end>start)total+=end.Value-start;
  }
  return total;
 }
}
