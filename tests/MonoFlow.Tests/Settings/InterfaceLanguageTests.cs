using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using System.Text.Json;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Interface_language_is_account_scoped_persistent_and_does_not_change_authorization()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var me=new InterfaceLanguageService(new FixedUser(f.User),f.Db);var initial=await me.GetAsync();Assert.Equal("zh-CN",initial.EffectiveLanguage);Assert.Equal(0,initial.Revision);
  var before=await f.Workspace.MeAsync();var version=await f.Sql.ExecuteScalarAsync<long>("SELECT version FROM users WHERE id=@Id",new{Id=f.User});
  var other=await GroupUser(f,"language-other",[]);var otherSettings=new InterfaceLanguageService(new FixedUser(other.Id),f.Db);
  var saved=await me.SaveAsync("en-US",0);Assert.Equal(1,saved.Revision);Assert.Equal("en-US",(await new InterfaceLanguageService(new FixedUser(f.User),f.Db).GetAsync()).EffectiveLanguage);
  Assert.Equal("zh-CN",(await otherSettings.GetAsync()).EffectiveLanguage);Assert.Equal(before.Grants,(await f.Workspace.MeAsync()).Grants);Assert.Equal(version,await f.Sql.ExecuteScalarAsync<long>("SELECT version FROM users WHERE id=@Id",new{Id=f.User}));
  await Assert.ThrowsAsync<RuleViolation>(()=>me.SaveAsync("xx-XX",1));await Assert.ThrowsAsync<RuleViolation>(()=>me.SaveAsync("zh-CN",0));Assert.Equal("en-US",(await me.GetAsync()).EffectiveLanguage);
  await otherSettings.SaveAsync("en-US",0);await me.SaveAsync(null,1);Assert.Equal("zh-CN",(await me.GetAsync()).EffectiveLanguage);Assert.Null((await me.GetAsync()).LanguageOverride);Assert.Equal("en-US",(await otherSettings.GetAsync()).EffectiveLanguage);
  await f.Sql.ExecuteAsync("UPDATE users SET active=false WHERE id=@Id",new{other.Id});await Assert.ThrowsAsync<RuleViolation>(()=>otherSettings.GetAsync());await Assert.ThrowsAsync<RuleViolation>(()=>otherSettings.SaveAsync("zh-CN",1));
 });
 [PostgreSqlFact]
 public Task Interface_language_concurrent_changes_require_current_revision_and_migration_is_repeatable()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var language=new InterfaceLanguageService(new FixedUser(f.User),f.Db);
  var outcomes=await Task.WhenAll(new[]{"zh-CN","en-US"}.Select(async value=>{try{await language.SaveAsync(value,0);return true;}catch(RuleViolation){return false;}}));Assert.Single(outcomes,x=>x);Assert.Equal(1,(await language.GetAsync()).Revision);
  var saved=await language.GetAsync();await f.Db.MigrateAsync();await f.Db.MigrateAsync();Assert.Equal(saved.EffectiveLanguage,(await language.GetAsync()).EffectiveLanguage);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM schemaversions WHERE scriptname=@baseline",new{baseline=DatabaseMigrator.BaselineName}));
 });
 [PostgreSqlFact]
 public Task Agent_language_is_snapshotted_and_switching_does_not_invalidate_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var language=new InterfaceLanguageService(new FixedUser(f.User),f.Db);await language.SaveAsync("en-US",0);var model=new LanguageBrain(f.Model);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var conversation=await agent.CreateAsync();bool changed=false;
  f.Model.During=async()=>{if(!changed){changed=true;await language.SaveAsync("zh-CN",1);}};
  await agent.SendAsync(conversation,Guid.NewGuid(),"准备报价，保持中文业务名称");var before=await agent.GetAsync(conversation);Assert.All(model.Prompts,p=>Assert.Contains("Reply in English",p));Assert.Equal("Take a look, and I'll save it once you confirm.",Assert.Single(before.Turns).Answer);
  Assert.Equal("en-US",await f.Sql.ExecuteScalarAsync<string>("SELECT policy_json::jsonb->>'replyLanguage' FROM agent_turns WHERE conversation_id=@conversation",new{conversation}));
  var proposal=Assert.Single(before.Proposals);var preview=JsonSerializer.Deserialize<AgentQuotePreview>(proposal.PreviewJson)!;Assert.Equal("小易测试客户",preview.CustomerName);Assert.Equal("秘密条款",preview.Terms);
  await language.SaveAsync("en-US",2);var after=Assert.Single((await agent.GetAsync(conversation)).Proposals);Assert.Equal(proposal.Hash,after.Hash);Assert.Equal(proposal.PreviewJson,after.PreviewJson);Assert.Equal(proposal.State,after.State);
  var id=await agent.ConfirmAsync(conversation,proposal.Id,proposal.Hash);var order=await new SalesService(new FixedUser(f.User),f.Db).QuoteAsync(id);Assert.Equal(preview.CustomerName,order.CustomerName);Assert.Equal(preview.Totals.Gross,order.Gross);Assert.Equal(preview.Terms,order.Terms);Assert.Equal("draft",order.Status);
 });
 [PostgreSqlFact]
 public Task Group_language_follows_requester_and_does_not_change_members_or_tool_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var member=await GroupUser(f,"english-member",[]);await member.Agent.SetPreferenceAsync("direct");var settings=new InterfaceLanguageService(new FixedUser(member.Id),f.Db);await settings.SaveAsync("en-US",0);
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"原始中文群名",[member.Id]));var brain=new LanguageBrain(null);var agent=new AgentService(new FixedUser(member.Id),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(group,Guid.NewGuid(),"Hello",default,f.User);
  Assert.All(brain.Prompts,p=>Assert.Contains("Reply in English",p));Assert.Equal(new[]{"usage_help","discard_proposal","read_conversation_message","prepare_operations"}.OrderBy(x=>x),brain.Tools.OrderBy(x=>x));Assert.Equal("原始中文群名",(await agent.GetAsync(group)).Conversation.Title);Assert.Equal(2,(await agent.GetAsync(group)).Members.Count);
  Assert.Equal("en-US",await f.Sql.ExecuteScalarAsync<string>("SELECT policy_json::jsonb->>'replyLanguage' FROM agent_turns WHERE conversation_id=@group",new{group}));Assert.Equal("zh-CN",(await new InterfaceLanguageService(new FixedUser(f.User),f.Db).GetAsync()).EffectiveLanguage);
 });
 sealed class LanguageBrain(IAgentModel? inner):IAgentModel
 {
  public List<string> Prompts=[];public string[] Tools=[];
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Tools=tools.Select(t=>t.Name).ToArray();var array=JsonSerializer.SerializeToElement(messages).EnumerateArray();Prompts.Add(string.Join("\n",array.Where(x=>x.GetProperty("role").GetString()=="system").Select(x=>x.GetProperty("content").GetString())));
   return inner?.CompleteAsync(c,messages,tools,token)??Task.FromResult(new AgentModelReply("Hello"));
  }
 }
}
