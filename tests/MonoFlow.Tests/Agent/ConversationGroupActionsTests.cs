using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;
public sealed class ConversationGroupActionsTests
{
 [Theory][InlineData(true,true)][InlineData(true,false)][InlineData(false,true)][InlineData(false,false)]
 public async Task Group_menu_only_offers_history_clear_to_owner_and_disables_actions_while_busy(bool owner,bool busy)
 {
  var viewer=Guid.NewGuid();var group=new AgentConversation{Id=Guid.NewGuid(),Kind="group",OwnerId=owner?viewer:Guid.NewGuid()};
  using var text=new UiText(null!,null!,new LanguageNotifications(),new Js(),NullLogger<UiText>.Instance);await using var services=new ServiceCollection().AddLogging().AddSingleton(text).BuildServiceProvider();await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var html=await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode((await renderer.RenderComponentAsync<ConversationGroupActions>(ParameterView.FromDictionary(new Dictionary<string,object?>{{"Conversation",group},{"ViewerId",viewer},{"Busy",busy}}))).ToHtmlString()));
  Assert.Contains("管理成员",html);Assert.Contains(owner?"解散群聊":"退出群聊",html);Assert.DoesNotContain(owner?"退出群聊":"解散群聊",html);
  Assert.Equal(owner,html.Contains("清空群聊历史"));
  Assert.Equal(busy?(owner?2:1):0,html.Split("disabled").Length-1);
 }
 [Fact]public void Deletion_resolves_nonadjacent_continuations_to_original_author_without_merging_display_order()
 {
  var owner=Guid.NewGuid();var member=Guid.NewGuid();var conversation=new AgentConversation{Kind="group",OwnerId=owner};var root=new AgentTurn{Id=Guid.NewGuid(),AuthorId=member};var other=new AgentTurn{Id=Guid.NewGuid(),AuthorId=owner};var proposal=new AgentProposal{Id=Guid.NewGuid(),TurnId=root.Id};var continuation=new AgentTurn{Id=Guid.NewGuid(),AuthorId=owner,ContinuationProposalId=proposal.Id};
  var reply=ConversationReplyGroup.ForDeletion([root,other,continuation],[proposal],continuation.Id)!;Assert.Equal(new[]{root.Id,continuation.Id},reply.Turns.Select(t=>t.Id));Assert.True(reply.CanDelete(conversation,member));Assert.True(reply.CanDelete(conversation,owner));Assert.False(reply.CanDelete(conversation,Guid.NewGuid()));Assert.Equal(3,ConversationReplyGroup.Build([root,other,continuation],[proposal]).Count);Assert.Null(ConversationReplyGroup.ForDeletion([other,continuation],[proposal],continuation.Id));
 }
 sealed class Js:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string name,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string name,CancellationToken token,object?[]? args)=>InvokeAsync<T>(name,args);
 }
}
