using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ConversationReplyLayoutTests
{
 static AgentTurn Message(string text)=>new(){Id=Guid.NewGuid(),Input=text,InvokeAgent=false,State="ready",AuthorId=Guid.NewGuid(),CreatedAt=DateTime.UtcNow};
 static AgentTurn Reply(params AgentTurn[] messages)=>new(){Id=Guid.NewGuid(),InvokeAgent=true,State="ready",Answer="统一回复",CreatedAt=DateTime.UtcNow,PolicyJson=JsonSerializer.Serialize(new{groupReply="automatic",groupMessageIds=messages.Select(m=>m.Id)})};
 static void Receive(AgentTurn input,AgentTurn reply,bool received=true)=>input.PolicyJson=JsonSerializer.Serialize(new{receivedByTurn=reply.Id,inputReceived=received});
 static IReadOnlyList<ConversationReplyBlock> Layout(AgentTurn[] turns,AgentProposal[]? proposals=null)=>ConversationReplyLayout.Build(turns,ConversationReplyGroup.Build(turns,proposals??[]),g=>g.Last.State=="running"||g.Last.Answer.Length>0||g.Last.Error.Length>0);
 static Guid[] Inputs(IEnumerable<ConversationReplyBlock> blocks)=>blocks.SelectMany(b=>b.Inputs.Select(i=>i.Message.Id)).ToArray();
 [Fact]public void Initial_and_received_messages_precede_one_reply_without_changing_source_ownership()
 {
  var first=Message("请查电脑");var reply=Reply(first);var later=Message("电脑链接发我一下");Receive(later,reply);
  var groups=ConversationReplyGroup.Build([first,reply,later],[]);var before=groups.Select(g=>g.Turns.ToArray()).ToArray();
  var block=Assert.Single(ConversationReplyLayout.Build([first,reply,later],groups,_=>true));
  Assert.Equal(reply.Id,block.Id);Assert.Equal(new[]{first.Id,later.Id},Inputs([block]));Assert.True(block.Inputs[1].Supplement);
  Assert.Same(groups[2],block.Inputs[1].Source);Assert.True(block.Inputs[1].IsRoot);Assert.Equal("统一回复",reply.Answer);
  for(var i=0;i<groups.Count;i++)Assert.Equal(before[i],groups[i].Turns);
 }
 [Theory][InlineData("running")][InlineData("failed")]
 public void Unreceived_messages_stay_after_the_reply(string state)
 {
  var first=Message("请求");var reply=Reply(first);reply.State=state;var waiting=Message("补充");Receive(waiting,reply,false);
  var blocks=Layout([first,reply,waiting]);Assert.Equal(new[]{reply.Id,waiting.Id},blocks.Select(b=>b.Id));Assert.False(blocks[1].Inputs[0].Supplement);
 }
 [Fact]public void Missing_target_keeps_message_until_its_reply_is_loaded()
 {
  var first=Message("请求");var reply=Reply(first);var later=Message("补充");Receive(later,reply);
  Assert.Equal(later.Id,Assert.Single(Layout([later])).Id);
  var block=Assert.Single(Layout([first,reply,later]));Assert.Equal(new[]{first.Id,later.Id},Inputs([block]));
 }
 [Fact]public void Silent_reply_does_not_pull_messages_out_of_chronological_positions()
 {
  var first=Message("讨论");var reply=Reply(first);reply.Answer="";var later=Message("补充");Receive(later,reply);
  Assert.Equal(new[]{first.Id,reply.Id,later.Id},Layout([first,reply,later]).Select(b=>b.Id));
 }
 [Fact]public void Different_authors_and_interleaved_rounds_use_ids_and_original_input_order()
 {
  var a=Message("甲");var one=Reply(a);var b=Message("乙");var two=Reply(b);var c=Message("丙");var d=Message("丁");Receive(c,one);Receive(d,two);
  // Display does not reorder equal/edited timestamps or infer targets from authors.
  c.CreatedAt=a.CreatedAt.AddDays(-1);d.AuthorId=a.AuthorId;
  var blocks=Layout([a,one,b,two,c,d]);Assert.Equal(new[]{one.Id,two.Id},blocks.Select(b=>b.Id));
  Assert.Equal(new[]{a.Id,c.Id},Inputs(blocks.Take(1)));Assert.Equal(new[]{b.Id,d.Id},Inputs(blocks.Skip(1)));
  Assert.Equal(4,Inputs(blocks).Distinct().Count());
 }
 [Fact]public void Private_append_waiting_input_and_confirmation_chain_keep_execution_groups_intact()
 {
  var first=Message("原请求");first.InvokeAgent=true;first.Answer="确认";
  var accepted=Message("已接收");accepted.PolicyJson=JsonSerializer.Serialize(new{appendTo=first.Id,inputReceived=true});
  var waiting=Message("等待");waiting.PolicyJson=JsonSerializer.Serialize(new{appendTo=first.Id,inputReceived=false});
  var proposal=new AgentProposal{Id=Guid.NewGuid(),TurnId=first.Id};var continued=Reply();continued.PolicyJson="{}";continued.ContinuationProposalId=proposal.Id;
  var blocks=Layout([first,accepted,waiting,continued],[proposal]);Assert.Equal(new[]{first.Id,waiting.Id},blocks.Select(b=>b.Id));
  Assert.Equal(new[]{first.Id,accepted.Id},Inputs(blocks.Take(1)));Assert.False(blocks[0].Inputs[1].IsRoot);
  Assert.Equal(4,blocks[0].Reply!.Turns.Count);Assert.Same(continued,blocks[0].Reply!.Last);
 }
 [Fact]public void An_orphan_append_is_visible_but_does_not_create_an_assistant_response()
 {
  var input=Message("缺少历史父轮");input.PolicyJson=JsonSerializer.Serialize(new{appendTo=Guid.NewGuid(),inputReceived=true});
  var block=Assert.Single(Layout([input]));Assert.Null(block.Reply);Assert.Equal(input.Id,Assert.Single(block.Inputs).Message.Id);
 }
 [Fact]public void Unrelated_message_is_not_moved_even_with_matching_author_and_text()
 {
  var first=Message("链接");var reply=Reply(first);var other=Message("链接");other.AuthorId=first.AuthorId;
  var blocks=Layout([first,reply,other]);Assert.Equal(other.Id,blocks[1].Id);Assert.Single(blocks[0].Inputs);
 }
 [Fact]public void Received_message_can_target_a_loaded_confirmation_turn()
 {
  var first=Reply();var proposal=new AgentProposal{Id=Guid.NewGuid(),TurnId=first.Id};var continued=Reply();continued.PolicyJson="{}";continued.ContinuationProposalId=proposal.Id;
  var input=Message("确认后的补充");Receive(input,continued);
  var block=Assert.Single(Layout([first,continued,input],[proposal]));Assert.Equal(first.Id,block.Id);Assert.Equal(input.Id,Assert.Single(block.Inputs).Message.Id);
 }
}
