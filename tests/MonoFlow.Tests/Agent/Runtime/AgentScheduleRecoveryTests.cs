using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentScheduleRecoveryTests
{
 static AgentScheduledRun Run(int index,string state)=>new(){Id=Guid.Parse($"00000000-0000-0000-0000-{index:000000000000}"),ScheduledFor=new DateTime(2026,10,20,0,0,0,DateTimeKind.Utc),State=state};
 static IReadOnlyList<AgentScheduledRun> Page(IEnumerable<AgentScheduledRun> rows,AgentScheduleRecoveryCursor? after)=>
  rows.Where(r=>after is null||r.ScheduledFor>after.ScheduledFor||r.ScheduledFor==after.ScheduledFor&&r.Id.CompareTo(after.Id)>0)
   .OrderBy(r=>r.ScheduledFor).ThenBy(r=>r.Id).Take(100).ToArray();

 [Fact]public async Task Large_unchanged_approval_backlog_cannot_block_expired_runs_or_later_approvals()
 {
  var running=Enumerable.Range(1000,150).Select(i=>Run(i,"running")).ToArray();
  var pending=Enumerable.Range(1,250).Select(i=>Run(i,"awaiting_confirmation")).ToArray();
  var seen=new List<Guid>();var progress=new AgentScheduleRecoveryProgress();
  for(var tick=0;tick<3;tick++){
   progress=await Workspace.RecoverScheduleBatchAsync(progress,
    (waiting,after)=>Task.FromResult(Page(waiting?pending:running,after)),
    r=>{seen.Add(r.Id);return Task.CompletedTask;}); // Deliberately leave every row unchanged.
   if(tick==0){Assert.Equal(running[0].Id,seen[0]);Assert.Equal(running[99].Id,seen[99]);Assert.Equal(pending[0].Id,seen[100]);}
  }
  Assert.All(running.Concat(pending),r=>Assert.Contains(r.Id,seen));
 }
 [Fact]public async Task Cursor_wrap_revisits_earlier_rows_and_rows_skipped_while_locked()
 {
  var pending=Enumerable.Range(1,102).Select(i=>Run(i,"awaiting_confirmation")).ToList();
  var locked=pending[0];var visits=new List<Guid>();var lockedNow=true;
  Task<IReadOnlyList<AgentScheduledRun>> Read(bool waiting,AgentScheduleRecoveryCursor? after)=>
   Task.FromResult(waiting?Page(pending.Where(r=>!lockedNow||r.Id!=locked.Id),after):(IReadOnlyList<AgentScheduledRun>)[]);
  Task Reconcile(AgentScheduledRun r){visits.Add(r.Id);return Task.CompletedTask;}
  var progress=await Workspace.RecoverScheduleBatchAsync(new(),Read,Reconcile);
  Assert.DoesNotContain(locked.Id,visits);Assert.NotNull(progress.Pending);
  lockedNow=false;var inserted=Run(0,"awaiting_confirmation");pending.Add(inserted);
  progress=await Workspace.RecoverScheduleBatchAsync(progress,Read,Reconcile);Assert.Null(progress.Pending);
  await Workspace.RecoverScheduleBatchAsync(progress,Read,Reconcile);
  Assert.Contains(locked.Id,visits);Assert.Contains(inserted.Id,visits);
 }
 [Fact]public async Task Failed_batch_does_not_publish_an_advanced_cursor()
 {
  var rows=Enumerable.Range(1,100).Select(i=>Run(i,"awaiting_confirmation")).ToArray();
  var progress=new AgentScheduleRecoveryProgress();var original=progress;
  await Assert.ThrowsAsync<IOException>(async()=>progress=await Workspace.RecoverScheduleBatchAsync(progress,
   (waiting,after)=>Task.FromResult(waiting?Page(rows,after):(IReadOnlyList<AgentScheduledRun>)[]),
   _=>throw new IOException("Transaction failed")));
  Assert.Same(original,progress);Assert.Null(progress.Pending);
 }
}
