using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class AgentProposalPresentationTests
{
 [Fact]public void Pending_proposal_is_reviewable_only_before_expiry()
 {
  var future=new AgentProposal{State="pending",ExpiresAt=DateTime.UtcNow.AddMinutes(1)};
  var past=new AgentProposal{State="pending",ExpiresAt=DateTime.UtcNow.AddSeconds(-1)};
  Assert.True(AgentProposalPresentation.CanReview(future));
  Assert.False(AgentProposalPresentation.CanReview(past));
  Assert.Equal("已过期",AgentProposalPresentation.State(past));
 }
 [Theory]
 [InlineData("pending",false,"已准备，尚未提交",false)]
 [InlineData("pending",true,"待核对确认",true)]
 [InlineData("superseded",true,"已替换",false)]
 public void Only_an_issued_current_card_has_a_location(string state,bool issued,string label,bool hasLocation)
 {
  var proposal=new AgentProposal{State=state,ApprovalReady=issued,ExpiresAt=DateTime.UtcNow.AddMinutes(1),ConversationId=Guid.NewGuid(),TurnId=Guid.NewGuid()};
  Assert.Equal(label,AgentProposalPresentation.State(proposal));
  Assert.Equal(hasLocation?$"/xiaoyi/{proposal.ConversationId}?message={proposal.TurnId}":null,proposal.ConfirmationCardUrl());
 }
 [Fact]public void Confirmed_proposal_is_never_reviewable()
 {
  var proposal=new AgentProposal{State="confirmed",ExpiresAt=DateTime.UtcNow.AddMinutes(1)};
  Assert.False(AgentProposalPresentation.CanReview(proposal));
 }
}
