using MonoFlow.Application;
using Xunit;

namespace MonoFlow.Tests;

// The request already advertises parallel calls and the framework is allowed to fan them out, so this gate is
// what actually bounds concurrency: several reads may overlap, while anything that can change state has to take
// the whole budget plus the writer lock, so a draft or a commit never runs beside a read.
public sealed class AgentToolConcurrencyTests
{
 [Fact]
 public async Task Reads_overlap_up_to_the_budget_and_the_next_one_waits()
 {
  using var gate=new AgentToolConcurrency(3);
  var held=new IDisposable[3];
  for(var i=0;i<3;i++)held[i]=await gate.EnterAsync(true,CancellationToken.None);
  using(var early=new CancellationTokenSource(50))await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>gate.EnterAsync(true,early.Token));
  held[0].Dispose();
  var fourth=await gate.EnterAsync(true,CancellationToken.None);
  fourth.Dispose();
  foreach(var slot in held.Skip(1))slot.Dispose();
 }

 [Fact]
 public async Task A_write_waits_for_every_read_then_excludes_reads()
 {
  using var gate=new AgentToolConcurrency(3);
  var read=await gate.EnterAsync(true,CancellationToken.None);
  using(var early=new CancellationTokenSource(50))await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>gate.EnterAsync(false,early.Token));
  read.Dispose();
  var write=await gate.EnterAsync(false,CancellationToken.None);
  using(var blocked=new CancellationTokenSource(50))await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>gate.EnterAsync(true,blocked.Token));
  write.Dispose();
  (await gate.EnterAsync(true,CancellationToken.None)).Dispose();
 }
}
