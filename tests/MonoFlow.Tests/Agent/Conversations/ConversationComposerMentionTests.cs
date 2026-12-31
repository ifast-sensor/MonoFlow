using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class ConversationComposerSuggestionTests
{
 [Fact]public async Task Colleagues_are_filtered_and_selected_one_at_a_time_by_identity()
 {
  var first=new ConversationMember(Guid.NewGuid(),"张工",true,0,"zhang.a");var second=new ConversationMember(Guid.NewGuid(),"张工",true,0,"zhang.b");var stopped=new ConversationMember(Guid.NewGuid(),"张停用",false,0);
  await using var h=new Harness();await h.Mount(new(){["Group"]=true,["Members"]=new[]{first,second,stopped}});
  await h.Input("请核对 @张");Assert.Equal(new[]{first.Id.ToString(),second.Id.ToString()},await h.Candidates());
  await h.Key("ArrowDown");await h.Click("data-conversation-mention",second.Id.ToString());Assert.Equal("请核对 ",h.Composer.Text);
  await h.Input("请核对 @张");Assert.Equal([first.Id.ToString()],await h.Candidates());
  await h.Click("data-conversation-mention",first.Id.ToString());await h.Input("请核对 @Xiaoyi");await h.Input("请核对 @Xiaoyi ");
  await h.Click("data-conversation-send");var sent=Assert.Single(h.Sent);Assert.Equal("请核对 ",sent.Text);
  Assert.Equal(new[]{second.Id.ToString(),first.Id.ToString(),"xiaoyi"},sent.Mentions.Select(m=>m.Id));Assert.False(sent.InvokeAgent);
  await h.Reset();Assert.False(h.Drafts.Any);
 }
 [Fact]public async Task Account_search_is_case_insensitive_and_removing_one_tag_keeps_the_other()
 {
  var member=new ConversationMember(Guid.NewGuid(),"张工",true,0,"Zhang.A");await using var h=new Harness();await h.Mount(new(){["Group"]=true,["Members"]=new[]{member}});
  await h.Input("@zhang.a");Assert.Equal([member.Id.ToString()],await h.Candidates());await h.Click("data-conversation-mention",member.Id.ToString());
  await h.Input("@小易");await h.Input("@小易 ");await h.Input("一起看一下");
  await h.Click("data-conversation-remove-mention",member.Id.ToString());await h.Click("data-conversation-send");Assert.Equal([ConversationMention.Xiaoyi],Assert.Single(h.Sent).Mentions);
 }
 [Fact]public async Task Colleagues_are_not_offered_in_private_chat_and_escape_dismisses_group_candidates()
 {
  var member=new ConversationMember(Guid.NewGuid(),"张工",true,0);await using var h=new Harness();await h.Mount(new(){["Members"]=new[]{member}});
  await h.Input("@张");Assert.Empty(await h.Candidates());await h.Update(new(){["Group"]=true});await h.Input("@张");Assert.Single(await h.Candidates());await h.Key("Escape");Assert.Empty(await h.Candidates());
 }
 [Theory][InlineData("@小易")][InlineData("＠小易")][InlineData("@Xiaoyi")][InlineData("@xiaoyi")][InlineData("＠XIAOYI")]
 public async Task Typing_a_complete_name_then_space_creates_a_structured_mention(string name)
 {
  await using var h=new Harness();await h.Mount(new(){["Group"]=true});
  await h.Input(name);await h.Input(name+" ");Assert.Equal("",h.Composer.Text);Assert.Empty(h.Sent);
  await h.Input("查一下客户");await h.Click("data-conversation-send");
  var sent=Assert.Single(h.Sent);Assert.Equal("查一下客户",sent.Text);Assert.Equal([ConversationMention.Xiaoyi],sent.Mentions);Assert.False(sent.InvokeAgent);
 }
 [Theory][InlineData("@小易")][InlineData("＠xIaOyI")]
 public async Task Sending_recognises_a_complete_trailing_mention_without_a_candidate_click(string name)
 {
  await using var h=new Harness();await h.Mount(new(){["Group"]=true});
  await h.Input("查一下客户 "+name);await h.Click("data-conversation-send");
  var sent=Assert.Single(h.Sent);Assert.Equal("查一下客户 ",sent.Text);Assert.Equal([ConversationMention.Xiaoyi],sent.Mentions);
 }
 [Fact]public async Task Removing_a_mention_preserves_the_message_and_returns_focus_to_the_input()
 {
  await using var h=new Harness();await h.Mount(new(){["Group"]=true});
  await h.Input("@小易");await h.Input("@小易 ");await h.Input("上面这个图再看一下");var focus=h.FocusCalls;
  await h.Click("data-conversation-remove-mention");
  Assert.Equal("上面这个图再看一下",h.Composer.Text);Assert.Equal(focus+1,h.FocusCalls);Assert.True(h.Drafts.Any);
  await h.Click("data-conversation-send");Assert.Empty(Assert.Single(h.Sent).Mentions);
 }
 [Fact]public async Task Sending_only_a_mention_keeps_the_chip_without_sending_an_empty_message()
 {
  await using var h=new Harness();await h.Mount(new(){["Group"]=true});
  await h.Input("@小易");await h.Click("data-conversation-send");Assert.Empty(h.Sent);Assert.Equal("",h.Composer.Text);Assert.True(h.Drafts.Any);Assert.Equal(1,h.FocusCalls);
  await h.Input("再看看");await h.Click("data-conversation-send");Assert.Equal([ConversationMention.Xiaoyi],Assert.Single(h.Sent).Mentions);
 }
 [Theory][InlineData("@小易")][InlineData("＠Xiaoyi")]
 public async Task Pasted_names_remain_literal_even_when_followed_by_a_space(string name)
 {
  await using var h=new Harness();await h.Mount(new(){["Group"]=true});
  await h.Paste();await h.Input(name);await h.Input(name+" ");await h.Input(name+" 保留原文");await h.Click("data-conversation-send");
  var sent=Assert.Single(h.Sent);Assert.Equal(name+" 保留原文",sent.Text);Assert.Empty(sent.Mentions);
 }
 [Theory][InlineData("@XiaoyiTeam")][InlineData("mail@xiaoyi")][InlineData("@小易助手")]
 public async Task Other_names_and_email_fragments_are_not_converted(string text)
 {
  await using var h=new Harness();await h.Mount(new(){["Group"]=true});await h.Input(text);await h.Click("data-conversation-send");
  var sent=Assert.Single(h.Sent);Assert.Equal(text,sent.Text);Assert.Empty(sent.Mentions);
 }
}
