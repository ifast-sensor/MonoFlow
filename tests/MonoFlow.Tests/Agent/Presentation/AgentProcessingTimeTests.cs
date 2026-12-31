using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentProcessingTimeTests
{
 static readonly DateTime Start=new(2026,10,11,0,0,0,DateTimeKind.Utc);
 static AgentTurn Turn(DateTime start,string state="running")=>new(){Id=Guid.NewGuid(),CreatedAt=start,State=state};
 static AgentProgressEvent Event(AgentTurn turn,int sequence,string kind,DateTime time)=>new(turn.Id,sequence,0,kind,"","",""){CreatedAt=time};
 [Fact]public void Running_time_uses_persisted_start_after_reload_and_never_goes_negative()
 {
  var turn=Turn(Start);
  Assert.Equal(TimeSpan.FromSeconds(75),AgentProcessingTime.Elapsed([turn],[],Start.AddSeconds(75)));
  Assert.Equal(TimeSpan.Zero,AgentProcessingTime.Elapsed([turn],[],Start.AddSeconds(-1)));
 }
 [Theory][InlineData("ready","completed")][InlineData("failed","failed")]
 public void Terminal_event_freezes_time_even_before_running_state_refresh(string state,string kind)
 {
  var turn=Turn(Start,state);
  var events=new[]{Event(turn,1,"started",Start.AddSeconds(2)),Event(turn,2,kind,Start.AddSeconds(12))};
  Assert.Equal(TimeSpan.FromSeconds(12),AgentProcessingTime.Elapsed([turn],events,Start.AddHours(1)));
  turn.State="running";
  Assert.Equal(TimeSpan.FromSeconds(12),AgentProcessingTime.Elapsed([turn],events,Start.AddHours(2)));
 }
 [Fact]public void Confirmation_continuations_add_processing_time_without_confirmation_wait()
 {
  var first=Turn(Start,"ready");var next=Turn(Start.AddMinutes(5));
  var events=new[]{Event(first,1,"completed",Start.AddSeconds(20)),Event(next,1,"started",next.CreatedAt.AddSeconds(3))};
  Assert.Equal(TimeSpan.FromSeconds(20),AgentProcessingTime.Elapsed([first],events,next.CreatedAt));
  Assert.Equal(TimeSpan.FromSeconds(27),AgentProcessingTime.Elapsed([first,next],events,next.CreatedAt.AddSeconds(7)));
 }
 [Fact]public void Initial_judgment_thinking_and_tools_share_one_origin_without_resetting()
 {
  var turn=Turn(Start);var now=Start.AddSeconds(30);
  var events=new[]{Event(turn,1,"started",Start.AddSeconds(3)),Event(turn,2,"participation",Start.AddSeconds(4)),Event(turn,3,"reasoning",Start.AddSeconds(10)),Event(turn,4,"tool_started",Start.AddSeconds(20))};
  for(var count=0;count<=events.Length;count++)
   Assert.Equal(TimeSpan.FromSeconds(30),AgentProcessingTime.Elapsed([turn],events.Take(count),now));
 }
 [Fact]public void Group_discussion_and_appended_input_do_not_add_processing_time()
 {
  var discussion=Turn(Start.AddMinutes(-5),"ready");discussion.InvokeAgent=false;
  var turn=Turn(Start);var input=Turn(Start.AddSeconds(5),"ready");input.InvokeAgent=false;
  Assert.Equal(TimeSpan.FromSeconds(12),AgentProcessingTime.Elapsed([discussion,turn,input],[],Start.AddSeconds(12)));
 }
 [Fact]public void Missing_creation_time_falls_back_to_recorded_start()
 {
  var turn=Turn(default,"ready");
  Assert.Equal(TimeSpan.FromSeconds(12),AgentProcessingTime.Elapsed([turn],[Event(turn,1,"started",Start),Event(turn,2,"completed",Start.AddSeconds(12))],Start.AddDays(1)));
 }
 [Fact]public void Historical_turn_without_finish_time_does_not_keep_counting()
 {
  var turn=Turn(Start,"failed");
  Assert.Null(AgentProcessingTime.Elapsed([turn],[Event(turn,1,"started",Start)],Start.AddDays(1)));
 }
}
