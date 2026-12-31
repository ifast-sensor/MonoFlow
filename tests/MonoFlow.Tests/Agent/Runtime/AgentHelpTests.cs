using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using System.Globalization;
using System.Resources;
using System.Text.Json;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Help_works_without_a_model_and_refreshes_role_permissions_without_business_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoints SET active_version_id=NULL");
  var user=await GroupUser(f,"help-reader",[new("order.view",DataScope.All)]);
  var help=await user.Agent.HelpAsync();Assert.False(help.Availability.Ready);Assert.False(help.Availability.CanConfigureModel);Assert.Contains(help.Topics,t=>t.Key=="orders");Assert.DoesNotContain(help.Topics,t=>t.Key=="quotations"||t.Key=="templates");
  Assert.DoesNotContain(help.Topics.SelectMany(t=>t.Links),l=>l.Href.Contains("new")&&l.Href!="/xiaoyi/groups/new");
  Assert.True((await f.Agent.AvailabilityAsync()).CanConfigureModel);Assert.False((await f.Agent.AvailabilityAsync()).ModelEnabled);
  Assert.Equal(0,f.Model.CallsInTurn);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_conversations"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id IN (SELECT role_id FROM user_roles WHERE user_id=@Id)",new{user.Id});Assert.DoesNotContain((await user.Agent.HelpAsync()).Topics,t=>t.Key=="orders");
  await f.Sql.ExecuteAsync("UPDATE users SET active=false WHERE id=@Id",new{user.Id});await Assert.ThrowsAsync<RuleViolation>(()=>user.Agent.HelpAsync());await Assert.ThrowsAsync<RuleViolation>(()=>user.Agent.AvailabilityAsync());
 });
 [PostgreSqlFact]
 public Task Help_tool_returns_versioned_topic_and_validates_arguments_without_preparing_a_document()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var model=new HelpBrain("{\"topic\":\"shipments\"}");var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"如何分批发货");var view=await agent.GetAsync(c);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Empty(view.Proposals);
  using var result=JsonDocument.Parse(model.Result);Assert.Equal(AgentHelpCatalog.Version,result.RootElement.GetProperty("version").GetString());Assert.Equal("shipments",Assert.Single(result.RootElement.GetProperty("instructions").EnumerateArray()).GetProperty("key").GetString());Assert.Contains("/shipments",model.Result);
  foreach(var invalid in new[]{"{\"topic\":\"../../settings\"}","{\"topic\":null}","{\"topic\":\"orders\",\"confirm\":true}","{\"topic\":\"orders\",\"topic\":\"shipments\"}"})
  {
   var invalidBrain=new HelpBrain(invalid);var bad=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(invalidBrain));var id=await bad.CreateAsync();await bad.SendAsync(id,Guid.NewGuid(),"帮助");var failed=await bad.GetAsync(id);Assert.Empty(failed.Proposals);Assert.DoesNotContain("instructions",invalidBrain.Result);Assert.True(invalidBrain.Result.Contains("blocked")||invalidBrain.Result.Contains("invalid_arguments")||failed.Turns.Single().State=="failed");
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]
 public Task Contract_help_matches_across_page_xiaoyi_and_mcp()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var help=await f.Agent.HelpAsync("contracts");
  var steps=Assert.Single(help.Topics).Steps;
  Assert.Contains(steps,s=>s.Contains("纠正录入")&&s.Contains("合同联系人")&&s.Contains("核对修改"));
  Assert.Contains(steps,s=>s.Contains("只改电话会保留姓名和邮箱"));
  Assert.Contains(steps,s=>s.Contains("contract.recording.correct"));

  Assert.Contains(steps,s=>s.Contains("替换文件")&&s.Contains("未被引用")&&s.Contains("仍为草稿"));
  Assert.Contains(steps,s=>s.Contains("补充协议")&&s.Contains("其他")&&s.Contains("上传附件"));
  Assert.Contains(steps,s=>s.Contains("更正凭证")&&s.Contains("旧件和更正记录保留"));
  Assert.Contains(steps,s=>s.Contains("attach_contract_file")&&s.Contains("replace_contract_evidence"));
  var model=new HelpBrain("""{"topic":"contracts"}""");
  var xiaoyi=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));
  var chat=await xiaoyi.CreateAsync();
  await xiaoyi.SendAsync(chat,Guid.NewGuid(),"归档后怎么补合同联系人？");
  var secret=await new PersonalApiTokens(new FixedUser(f.User),f.Db).CreateAsync("帮助核对");
  var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
  var mcp=new AgentAccessBusiness(new(identity!),f.Db);
  var reply=await mcp.CallAsync("usage_help",JsonSerializer.SerializeToElement(new{topic="contracts"}));
  using var toolResponse=JsonDocument.Parse(model.Result);
  foreach(var response in new[]{toolResponse.RootElement,JsonSerializer.SerializeToElement(reply,new JsonSerializerOptions(JsonSerializerDefaults.Web))}){
   Assert.Equal(help.Version,response.GetProperty("version").GetString());
   var topic=Assert.Single(response.GetProperty("instructions").EnumerateArray());
   Assert.Equal(steps,topic.GetProperty("steps").Deserialize<string[]>());
  }
 });
 [PostgreSqlFact]
 public Task Group_help_uses_common_member_permissions_and_legacy_empty_arguments_still_work()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var guest=await GroupUser(f,"help-guest",[]);await guest.Agent.SetPreferenceAsync("direct");
  var model=new HelpBrain("{\"topic\":\"orders\"}");var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"共同帮助",[guest.Id]));await agent.SendAsync(group,Guid.NewGuid(),"订单怎么用");
  using(var result=JsonDocument.Parse(model.Result)){Assert.True(result.RootElement.GetProperty("unavailable").GetBoolean());Assert.Empty(result.RootElement.GetProperty("instructions").EnumerateArray());Assert.DoesNotContain(result.RootElement.GetProperty("topics").EnumerateArray(),t=>t.GetProperty("key").GetString()=="orders");}
  Assert.DoesNotContain("/orders",model.Result);Assert.DoesNotContain("/agent/models",model.Result);
  var legacy=new HelpBrain("{}");agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(legacy));await agent.SendAsync(group,Guid.NewGuid(),"如何开始");Assert.Equal("ready",(await guest.Agent.GetAsync(group)).Turns.Last().State);Assert.Contains("/xiaoyi",legacy.Result);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_proposals"));
 });
 [Fact]
 public void Help_catalog_texts_have_chinese_and_english_resources()
 {
  var a=new Actor(Guid.NewGuid(),Guid.NewGuid(),"管理员",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var resources=new ResourceManager("MonoFlow.Web.Resources.Interface",typeof(MonoFlow.Web.UiText).Assembly);
  foreach(var topic in AgentHelpCatalog.For([a]))foreach(var text in new[]{topic.Title,topic.Summary}.Concat(topic.Steps))
   foreach(var language in new[]{"zh-CN","en-US"})Assert.NotNull(resources.GetString(text,CultureInfo.GetCultureInfo(language)));
 }
 [Fact]
 public void Help_catalog_rejects_unknown_topics_and_invalid_audiences_and_only_has_local_links()
 {
  var a=new Actor(Guid.NewGuid(),Guid.NewGuid(),"管理员",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  Assert.All(AgentHelpCatalog.For([a]).SelectMany(t=>t.Links),l=>{Assert.StartsWith("/",l.Href);Assert.DoesNotContain("//",l.Href);Assert.DoesNotContain(":",l.Href);});
  Assert.Throws<RuleViolation>(()=>AgentHelpCatalog.For([a],"/evil"));Assert.Throws<RuleViolation>(()=>AgentHelpCatalog.For([]));Assert.Throws<RuleViolation>(()=>AgentHelpCatalog.For([a,a with{CompanyId=Guid.NewGuid()}]));Assert.Throws<RuleViolation>(()=>AgentHelpCatalog.For([a with{Active=false}]));
 }
 sealed class HelpBrain(string arguments):IAgentModel
 {
  public string Result="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var json=JsonSerializer.SerializeToElement(messages);var array=json.EnumerateArray().ToArray();var lastUser=Array.FindLastIndex(array,m=>m.GetProperty("role").GetString()=="user");var result=array.Skip(lastUser+1).LastOrDefault(m=>m.GetProperty("role").GetString()=="tool");
   if(result.ValueKind==JsonValueKind.Undefined)return Task.FromResult(new AgentModelReply("",new("help", "usage_help",arguments)));
   Result=result.GetProperty("content").GetString()!;if(JsonDocument.Parse(Result).RootElement.TryGetProperty("error",out _))return Task.FromResult(new AgentModelReply("",new(Guid.NewGuid().ToString(),"usage_help",arguments)));return Task.FromResult(new AgentModelReply("已读取当前版本的使用帮助，请按操作说明办理。"));
  }
 }
}
