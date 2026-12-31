using System.Text.Json;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentReadProgressTests
{
 static readonly AgentTool Query=new("query","",default);
 readonly AgentReadProgress progress=new();
 bool Round(params string[] results)
 {
  foreach(var result in results)progress.Observe(Query,result);
  return progress.EndRound();
 }
 [Fact]public void Alternating_repeats_count_by_round_and_new_parallel_results_break_the_streak()
 {
  Assert.False(Round("A","A","A"));
  Assert.False(Round("B"));
  Assert.False(Round("A","B","B"));
  Assert.False(Round("B","C","A"));
  Assert.False(Round("A"));
  Assert.True(Round("B"));
  Assert.False(Round("C"));
  Assert.False(Round("D"));
  Assert.False(Round("B"));
  Assert.True(Round("A"));
 }
 [Fact]public void Only_observation_time_is_ignored_including_inside_batches()
 {
  string Page(int second,int page=1,int version=1,string date="2026-12-01")=>
   JsonSerializer.Serialize(new{items=new[]{new{observedAt=DateTime.UnixEpoch.AddSeconds(second),page,version,date}}});
  Assert.False(Round(Page(1)));
  Assert.False(Round(Page(2)));
  Assert.False(Round(Page(3,2)));
  Assert.False(Round(Page(4,2)));
  Assert.False(Round(Page(5,2,2)));
  Assert.False(Round(Page(6,2,2)));
  Assert.False(Round(Page(7,2,2,"2026-12-02")));
  Assert.False(Round(Page(8)));
  Assert.True(Round(Page(9)));
 }
 [Theory]
 [InlineData(AgentToolEffect.Prepare)]
 [InlineData(AgentToolEffect.Commit)]
 [InlineData(AgentToolEffect.AuxiliaryWrite)]
 [InlineData(null)]
 public void State_changes_and_additional_input_start_a_new_baseline(AgentToolEffect? effect)
 {
  Assert.False(Round("A"));
  Assert.False(Round("A"));
  if(effect.HasValue)progress.Observe(Query with{Effect=effect.Value},"A");
  else progress.Reset();
  Assert.False(Round("A"));
  Assert.False(Round("A"));
  Assert.False(Round("A"));
  Assert.True(Round("A"));
 }
}
