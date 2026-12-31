using MonoFlow.Domain;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ConversationReplyGroupTests
{
 [Fact]public void Deleting_a_group_message_includes_its_assistant_reply_and_confirmation_chain_only()
 {
  var first=Turn("");var second=Turn("");var reply=Turn("确认");
  reply.PolicyJson=System.Text.Json.JsonSerializer.Serialize(new{groupReply="automatic",groupMessageIds=new[]{first.Id,second.Id}});
  var proposal=Proposal(reply);var continued=Turn("已保存",proposal.Id);var unrelated=Turn("其他回复");
  var turns=new[]{first,second,reply,continued,unrelated};
  Assert.Equal(new[]{first.Id,reply.Id,continued.Id},ConversationReplyGroup.ForDeletion(turns,[proposal],first.Id)!.Turns.Select(t=>t.Id));
  Assert.Equal(new[]{reply.Id,continued.Id},ConversationReplyGroup.ForDeletion(turns,[proposal],continued.Id)!.Turns.Select(t=>t.Id));
 }
 static AgentTurn Turn(string answer,Guid? proposal=null)=>new(){Id=Guid.NewGuid(),Answer=answer,ContinuationProposalId=proposal};
 static AgentProposal Proposal(AgentTurn turn)=>new(){Id=Guid.NewGuid(),TurnId=turn.Id};
 [Fact]public void Confirmation_chains_stay_in_one_reply_and_keep_each_execution_identity()
 {
  var request=Turn("请确认客户");var p=Proposal(request);var next=Turn("客户已保存，请确认订单",p.Id);var q=Proposal(next);var last=Turn("订单已保存",q.Id);
  var group=Assert.Single(ConversationReplyGroup.Build([request,next,last],[p,q]));
  Assert.Equal(new[]{request.Id,next.Id,last.Id},group.Turns.Select(t=>t.Id));Assert.Same(last,group.Last);Assert.Equal("请确认客户\n\n客户已保存，请确认订单\n\n订单已保存",group.Answer);
 }
 [Fact]public void New_user_messages_and_unresolved_continuations_never_merge_into_another_reply()
 {
  var request=Turn("first");var p=Proposal(request);var user=Turn("new user");var late=Turn("late",p.Id);var unknown=Turn("unknown",Guid.NewGuid());
  var groups=ConversationReplyGroup.Build([request,user,late,unknown],[p]);Assert.Equal(4,groups.Count);
 }
 [Fact]public void Running_and_failed_continuations_remain_in_the_original_reply()
 {
  var request=Turn("确认");var p=Proposal(request);var resumed=Turn("",p.Id);resumed.State="running";
  var group=Assert.Single(ConversationReplyGroup.Build([request,resumed],[p]));Assert.Equal("running",group.Last.State);Assert.Equal("确认",group.Answer);
  resumed.State="failed";resumed.Error="interrupted";Assert.Equal("interrupted",group.Last.Error);
 }
}
