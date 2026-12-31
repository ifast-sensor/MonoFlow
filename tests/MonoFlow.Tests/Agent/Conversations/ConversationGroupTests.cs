using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using System.Text.Json;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<(Guid Id,AgentService Agent)> GroupUser(Fixture f,string name,List<Grant>? grants=null)
 {var role=new RoleInfo{Name=name,Grants=grants??PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await f.Workspace.SaveRoleAsync(role);var user=new UserEdit{Login=name,Name=name,Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);return(user.Id,new(new FixedUser(user.Id),f.Db,new ProposalRequestModel(f.Model)));}
 [PostgreSqlFact]
 public Task Group_preferences_invitations_and_join_cutoffs_are_enforced_transactionally()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var guest=await GroupUser(f,"guest");var direct=await GroupUser(f,"direct");await direct.Agent.SetPreferenceAsync("direct");Assert.Equal("ask",(await guest.Agent.PreferencesAsync()).Mode);
  var request=new CreateConversationGroup(Guid.NewGuid(),"交付讨论",[guest.Id,direct.Id],"创建时共享");var group=await f.Agent.CreateGroupAsync(request);Assert.Equal(group,await f.Agent.CreateGroupAsync(request));Assert.Single((await direct.Agent.PreferencesAsync()).Notices);Assert.Single((await direct.Agent.GetAsync(group)).Turns);await Assert.ThrowsAsync<RuleViolation>(()=>guest.Agent.GetAsync(group));
  await f.Agent.InviteAsync(group,guest.Id);var invitation=Assert.Single((await guest.Agent.PreferencesAsync()).Invitations);await guest.Agent.RespondInvitationAsync(invitation.Id,true);await guest.Agent.RespondInvitationAsync(invitation.Id,true);Assert.Empty((await guest.Agent.GetAsync(group)).Turns);await guest.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"加入后发言");Assert.Equal(2,(await f.Agent.GetAsync(group)).Turns.Count);Assert.Equal(0,f.Model.CallsInTurn);
  await guest.Agent.RemoveMemberAsync(group,guest.Id);await Assert.ThrowsAsync<RuleViolation>(()=>guest.Agent.GetAsync(group));await f.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"退出期间消息");await f.Agent.InviteAsync(group,guest.Id);await guest.Agent.RespondInvitationAsync(Assert.Single((await guest.Agent.PreferencesAsync()).Invitations).Id,true);Assert.Empty((await guest.Agent.GetAsync(group)).Turns);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.RemoveMemberAsync(group,f.User));await f.Agent.TransferGroupAsync(group,guest.Id);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.CloseGroupAsync(group));await guest.Agent.CloseGroupAsync(group);await Assert.ThrowsAsync<RuleViolation>(()=>direct.Agent.GetAsync(group));
 });
 [PostgreSqlFact]
 public Task Blocked_expired_and_cross_company_invitations_cannot_add_members()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var guest=await GroupUser(f,"guest");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"邀请验证",[]));await f.Agent.InviteAsync(group,guest.Id);var invitation=Assert.Single((await guest.Agent.PreferencesAsync()).Invitations);await guest.Agent.SetPreferenceAsync("blocked");Assert.Empty((await guest.Agent.PreferencesAsync()).Invitations);await Assert.ThrowsAsync<RuleViolation>(()=>guest.Agent.RespondInvitationAsync(invitation.Id,true));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.InviteAsync(group,guest.Id));
  await guest.Agent.SetPreferenceAsync("ask");await f.Agent.InviteAsync(group,guest.Id);invitation=Assert.Single((await guest.Agent.PreferencesAsync()).Invitations);await f.Sql.ExecuteAsync("UPDATE conversation_invitations SET expires_at=now()-interval '1 second' WHERE id=@Id",invitation);await Assert.ThrowsAsync<RuleViolation>(()=>guest.Agent.RespondInvitationAsync(invitation.Id,true));Assert.Empty((await guest.Agent.PreferencesAsync()).Invitations);
  await f.Agent.InviteAsync(group,guest.Id);invitation=Assert.Single((await guest.Agent.PreferencesAsync()).Invitations);await guest.Agent.RespondInvitationAsync(invitation.Id,false);Assert.Empty((await guest.Agent.PreferencesAsync()).Invitations);await Assert.ThrowsAsync<RuleViolation>(()=>guest.Agent.GetAsync(group));
  var company=Guid.NewGuid();var user=Guid.NewGuid();await f.Sql.ExecuteAsync("INSERT INTO companies VALUES(@company,'外部');INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@user,@company,'outside','外部','unused')",new{company,user});await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.InviteAsync(group,user));Assert.DoesNotContain(await f.Agent.PeopleAsync(""),p=>p.Id==user);
 });
 [PostgreSqlFact]
 public Task Group_query_uses_common_visibility_and_rebuilds_context_after_membership_change()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);var warehouse=await GroupUser(f,"warehouse",[new("order.view",DataScope.Delivery),new("shipment.view",DataScope.Delivery)]);await warehouse.Agent.SetPreferenceAsync("direct");await f.Sql.ExecuteAsync("INSERT INTO order_delivery_users SELECT company_id,id,@user FROM orders WHERE id=@id",new{user=warehouse.Id,id=ids.Order});
  var model=new QueryBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"共同查询",[warehouse.Id]));await agent.SendAsync(group,Guid.NewGuid(),"查询订单");Assert.DoesNotContain("prepare_order",model.LastTools);Assert.DoesNotContain("unitPrice",string.Join("",model.Results));Assert.DoesNotContain("商务秘密",string.Join("",model.Results));Assert.False(JsonDocument.Parse(model.Results[0]).RootElement.TryGetProperty("total",out _));Assert.Single((await warehouse.Agent.GetAsync(group)).Documents);
  await f.Sql.ExecuteAsync("DELETE FROM order_delivery_users WHERE user_id=@Id",new{warehouse.Id});var view=await warehouse.Agent.GetAsync(group);Assert.Empty(view.Documents);Assert.Empty(view.Events);Assert.Equal("",view.Turns.Single().Answer);Assert.Contains("不可访问",view.Turns.Single().Error);
  model.Detail=false;await agent.SendAsync(group,Guid.NewGuid(),"再次查询");Assert.Empty(JsonDocument.Parse(model.Results[0]).RootElement.GetProperty("items").EnumerateArray());
  await agent.RemoveMemberAsync(group,warehouse.Id);await warehouse.Agent.SetPreferenceAsync("ask");await agent.InviteAsync(group,warehouse.Id);await warehouse.Agent.RespondInvitationAsync(Assert.Single((await warehouse.Agent.PreferencesAsync()).Invitations).Id,true);Assert.Empty((await warehouse.Agent.GetAsync(group)).Turns);Assert.Empty((await warehouse.Agent.GetAsync(group)).Events);
 });
 [PostgreSqlFact]
 public Task Group_confirmation_requires_business_permission_and_is_idempotent()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var reader=await GroupUser(f,"requester",[new("customer.view",DataScope.All),new("product.view",DataScope.All),new("product.price.read",DataScope.All),new("quotation.view",DataScope.All),new("quotation.amount.read",DataScope.All)]);await reader.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"协作报价",[reader.Id]));await reader.Agent.SendAsync(group,Guid.NewGuid(),"准备报价",default,f.User);var p=Assert.Single((await reader.Agent.GetAsync(group)).Proposals);Assert.Equal(reader.Id,p.RequestedBy);Assert.Equal(f.User,p.ExecutorUserId);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));await Assert.ThrowsAsync<RuleViolation>(()=>reader.Agent.ConfirmAsync(group,p.Id,p.Hash));
  var saved=await Task.WhenAll(f.Agent.ConfirmAsync(group,p.Id,p.Hash),f.Agent.ConfirmAsync(group,p.Id,p.Hash));Assert.Equal(saved[0],saved[1]);Assert.Equal(f.User,await f.Sql.ExecuteScalarAsync<Guid>("SELECT owner_id FROM quotations WHERE id=@id",new{id=saved[0]}));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal("confirmed",(await reader.Agent.GetAsync(group)).Proposals.Single().State);
  await reader.Agent.SendAsync(group,Guid.NewGuid(),"再准备",default,f.User);p=(await f.Agent.GetAsync(group)).Proposals.Last();await f.Agent.RemoveMemberAsync(group,reader.Id);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(group,p.Id,p.Hash));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Membership_and_authorization_changes_during_model_run_prevent_publication()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var guest=await GroupUser(f,"guest");await guest.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"回写验证",[guest.Id]));f.Model.During=()=>f.Agent.RemoveMemberAsync(group,guest.Id);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价"));Assert.Empty((await f.Agent.GetAsync(group)).Proposals);Assert.Equal("failed",(await f.Agent.GetAsync(group)).Turns.Single().State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Shared_context_drops_pre_join_history_and_plain_chat_is_idempotent()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var guest=await GroupUser(f,"new-member");await guest.Agent.SetPreferenceAsync("direct");var model=new ContextBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"上下文隔离",[],"加入前私有讨论"));await agent.InviteAsync(group,guest.Id);var key=Guid.NewGuid();await guest.Agent.SendGroupMessageAsync(group,key,"加入后共同讨论");await guest.Agent.SendGroupMessageAsync(group,key,"加入后共同讨论");await Assert.ThrowsAsync<RuleViolation>(()=>agent.SendGroupMessageAsync(group,key,"冒用消息"));await agent.SendAsync(group,Guid.NewGuid(),"总结讨论");Assert.DoesNotContain("加入前私有讨论",model.Context);Assert.Contains("加入后共同讨论",model.Context);Assert.Equal(3,(await agent.GetAsync(group)).Turns.Count);Assert.Equal(2,(await guest.Agent.GetAsync(group)).Turns.Count);
 });
 [PostgreSqlFact]
 public Task Role_revocation_blocks_old_group_proposal_and_inflight_response()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var guest=await GroupUser(f,"role-member");await guest.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"角色变化",[guest.Id]));await guest.Agent.SendAsync(group,Guid.NewGuid(),"准备报价",default,f.User);var proposal=(await f.Agent.GetAsync(group)).Proposals.Single();await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id IN (SELECT role_id FROM user_roles WHERE user_id=@user) AND permission='quotation.amount.read'",new{user=guest.Id});Assert.Empty((await guest.Agent.GetAsync(group)).Proposals);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash));
  f.Model.Mode="text";f.Model.During=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id IN (SELECT role_id FROM user_roles WHERE user_id=@user) AND permission='product.view'",new{user=guest.Id});await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.SendAsync(group,Guid.NewGuid(),"只回答"));Assert.Equal("",await f.Sql.ExecuteScalarAsync<string>("SELECT answer FROM agent_turns WHERE conversation_id=@group ORDER BY sequence DESC LIMIT 1",new{group}));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 sealed class ContextBrain:IAgentModel
 {public string Context="";public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){Context=JsonSerializer.Serialize(messages,new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});return Task.FromResult(new AgentModelReply("已整理共同讨论。"));}}

}
