using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentContinuationContextTests
{
 [Fact]public void Confirmation_restores_old_origin_without_restoring_inaccessible_turns()
 {
  var source=new AgentTurn{Id=Guid.NewGuid()};var proposal=new AgentProposal{Id=Guid.NewGuid(),TurnId=source.Id};
  var recent=Enumerable.Range(0,5).Select(_=>new AgentTurn{Id=Guid.NewGuid()}).ToArray();
  var selected=AgentContinuationContext.SelectSourceTurns([source,..recent],[proposal],proposal);
  Assert.Contains(source,selected);Assert.Equal(4,selected.Count);Assert.DoesNotContain(recent[0],selected);
  Assert.DoesNotContain(source,AgentContinuationContext.SelectSourceTurns(recent,[proposal],proposal));
 }
 [Fact]public void Continuations_do_not_consume_all_recent_logical_work_slots()
 {
  var original=new AgentTurn{Id=Guid.NewGuid()};var unrelated=new AgentTurn{Id=Guid.NewGuid()};var proposal=new AgentProposal{Id=Guid.NewGuid(),TurnId=original.Id};
  var continuations=Enumerable.Range(0,4).Select(_=>new AgentTurn{Id=Guid.NewGuid(),ContinuationProposalId=proposal.Id}).ToArray();
  var selected=AgentContinuationContext.SelectSourceTurns([original,unrelated,..continuations],[proposal]);
  Assert.Contains(original,selected);Assert.Contains(unrelated,selected);
 }
 [Fact]public void Old_completed_proposals_leave_working_context_but_pending_and_selected_cards_remain()
 {
  var old=new AgentProposal{Id=Guid.NewGuid(),State="confirmed"};var pending=new AgentProposal{Id=Guid.NewGuid()};
  var finished=Enumerable.Range(0,20).Select(_=>new AgentProposal{Id=Guid.NewGuid(),State="cancelled"}).ToArray();
  var selected=AgentContinuationContext.WorkingProposals([old,pending,..finished]);
  Assert.Equal(9,selected.Count);Assert.Contains(pending,selected);Assert.DoesNotContain(old,selected);
  Assert.Contains(old,AgentContinuationContext.WorkingProposals([old,pending,..finished],old));
 }
}
