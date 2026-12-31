using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static UserEdit EditAccount(UserSummary u)=>new(){Id=u.Id,Login=u.Login,Name=u.Name,Active=u.Active,Version=u.Version,Roles=u.Roles.ToArray(),UserType=u.UserType,CustomerId=u.CustomerId};
 [PostgreSqlFact]public Task User_identity_roundtrips_customer_link_and_reclassification_invalidates_old_sessions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var role=new RoleInfo{Name="身份验收角色",Grants=[new("knowledge.view",DataScope.All),new("knowledge.write",DataScope.All),new("order.view",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);
  var user=new UserEdit{Login="identity-reader",Name="资料使用者",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);var auth=new AuthenticationService(f.Db);var login=(await auth.LoginAsync(user.Login,user.Password))!.Value;Assert.True(await auth.IsActiveAsync(user.Id,login.Version));var summary=(await f.Workspace.UsersAsync()).Single(u=>u.Id==user.Id);Assert.Equal("internal",summary.UserType);var change=EditAccount(summary);change.UserType="customer";change.CustomerId=f.Customer;await f.Workspace.SaveUserAsync(change);Assert.False(await auth.IsActiveAsync(user.Id,login.Version));var newLogin=(await auth.LoginAsync(user.Login,user.Password))!.Value;Assert.True(await auth.IsActiveAsync(user.Id,newLogin.Version));
  summary=(await f.Workspace.UsersAsync()).Single(u=>u.Id==user.Id);Assert.Equal("customer",summary.UserType);Assert.Equal(f.Customer,summary.CustomerId);Assert.Equal("AGENT-C",summary.CustomerCode);Assert.Equal("小易测试客户",summary.CustomerName);var reader=new WorkspaceService(new FixedUser(user.Id),f.Db);var actor=await reader.MeAsync();Assert.True(actor.IsCustomer);Assert.False(actor.Has("knowledge.write"));Assert.False(actor.Has("order.view"));await Assert.ThrowsAsync<RuleViolation>(()=>reader.CustomerAccountOptionsAsync(new()));
  var material=await IndexedKnowledge(f,"内部与客户区别","目标内容",shared:true);await Assert.ThrowsAsync<RuleViolation>(()=>Knowledge(f,user.Id).GetAsync(material));var d=await Knowledge(f).GetAsync(material);await Knowledge(f).PublishAsync(new(material,d.Version,Guid.NewGuid(),"publish",VersionId:d.LatestVersionId));Assert.Equal(material,(await Knowledge(f,user.Id).GetAsync(material)).Id);
  change=EditAccount(summary);change.UserType="internal";await f.Workspace.SaveUserAsync(change);Assert.Null((await f.Workspace.UsersAsync()).Single(u=>u.Id==user.Id).CustomerId);Assert.False(await auth.IsActiveAsync(user.Id,newLogin.Version));Assert.False((await reader.MeAsync()).IsCustomer);await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(change));
 });
 [PostgreSqlFact]public Task User_identity_validates_customer_selection_company_and_customer_deactivation_at_login_and_session_use()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var user=new UserEdit{Login="linked-account",Name="客户用户",Password="long-test-password",UserType="customer"};await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(user));Assert.DoesNotContain(await f.Workspace.UsersAsync(),u=>u.Id==user.Id);
  user.CustomerId=Guid.NewGuid();await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(user));user.UserType="outside";await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(user));user.UserType="customer";
  var company=Guid.NewGuid();var other=Guid.NewGuid();await f.Sql.ExecuteAsync("INSERT INTO companies VALUES(@company,'隔离客户公司'); INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@other,@company,'other-customer-owner','隔离用户','unused');",new{company,other});var foreign=new Customer{Code="FOREIGN",Name="其他公司客户",OwnerId=other,CompanyId=company};await f.Db.RunBusinessAsync(async db=>{await db.SaveCustomerAsync(new(other,company,"隔离用户",true,[]),foreign);return true;});user.CustomerId=foreign.Id;await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(user));
  user.CustomerId=f.Customer;await f.Workspace.SaveUserAsync(user);var auth=new AuthenticationService(f.Db);var login=(await auth.LoginAsync(user.Login,user.Password))!.Value;await f.Sql.ExecuteAsync("UPDATE customers SET active=false WHERE id=@id",new{id=f.Customer});Assert.Null(await auth.LoginAsync(user.Login,user.Password));Assert.False(await auth.IsActiveAsync(user.Id,login.Version));await Assert.ThrowsAsync<RuleViolation>(()=>new WorkspaceService(new FixedUser(user.Id),f.Db).MeAsync());
  var edited=EditAccount((await f.Workspace.UsersAsync()).Single(u=>u.Id==user.Id));await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(edited));edited.Active=false;await f.Workspace.SaveUserAsync(edited);Assert.False((await f.Workspace.UsersAsync()).Single(u=>u.Id==user.Id).Active);Assert.Equal(f.Customer,(await f.Workspace.UsersAsync()).Single(u=>u.Id==user.Id).CustomerId);
 });
 [PostgreSqlFact]public Task User_identity_protects_last_internal_admin_and_preserves_customer_references_on_deletion()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var admin=(await f.Workspace.UsersAsync()).Single(u=>u.Id==f.User);var edit=EditAccount(admin);edit.UserType="customer";edit.CustomerId=f.Customer;var failure=await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(edit));Assert.Contains("至少一个",failure.Message);Assert.False((await f.Workspace.MeAsync()).IsCustomer);Assert.Equal(admin.Version,(await f.Workspace.UsersAsync()).Single(u=>u.Id==f.User).Version);
  var customer=new Customer{Code="LINK-ONLY",Name="只关联账号的客户"};await f.Workspace.SaveCustomerAsync(customer);var user=new UserEdit{Login="reference-client",Name="关联账号",Password="long-test-password",UserType="customer",CustomerId=customer.Id,Roles=admin.Roles};await f.Workspace.SaveUserAsync(user);var client=await f.Db.RunAsync(db=>db.ActorAsync(user.Id));Assert.False(client.Has("system.user"));Assert.False(client.Has("system.role"));
  var preview=await f.Workspace.PreviewDeleteAsync("customer",[new(customer.Id,1)]);Assert.Equal("deactivate",Assert.Single(preview).Action);await f.Workspace.DeleteAsync("customer",[new(customer.Id,1)],preview.ToDictionary(p=>p.Id,p=>p.Action));Assert.False((await f.Workspace.CustomerAsync(customer.Id)).Active);Assert.Equal(customer.Id,await f.Sql.ExecuteScalarAsync<Guid>("SELECT customer_id FROM users WHERE id=@id",new{id=user.Id}));
 });
 [PostgreSqlFact]public Task User_identity_excludes_customers_from_staff_directories_and_internal_conversation_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var staff=await GroupUser(f,"changing-staff",[new("knowledge.view",DataScope.All)]);await staff.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"内部讨论",[staff.Id]));Assert.Single(await staff.Agent.ListAsync(),c=>c.Id==group);
  var changed=EditAccount((await f.Workspace.UsersAsync()).Single(u=>u.Id==staff.Id));changed.UserType="customer";changed.CustomerId=f.Customer;await f.Workspace.SaveUserAsync(changed);Assert.DoesNotContain(await f.Agent.PeopleAsync(""),p=>p.Id==staff.Id);Assert.DoesNotContain((await f.Workspace.CollaborationCandidatesAsync(f.Customer,new())).Items,p=>p.Id==staff.Id);Assert.Empty(await staff.Agent.PeopleAsync(""));Assert.DoesNotContain(await staff.Agent.ListAsync(),c=>c.Id==group);await Assert.ThrowsAsync<RuleViolation>(()=>staff.Agent.GetAsync(group));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.InviteAsync(group,staff.Id));await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.TransferGroupAsync(group,staff.Id));
  var owner=await GroupUser(f,"group-owner",[new("knowledge.view",DataScope.All)]);await owner.Agent.CreateGroupAsync(new(Guid.NewGuid(),"待移交群聊",[]));var owned=EditAccount((await f.Workspace.UsersAsync()).Single(u=>u.Id==owner.Id));owned.UserType="customer";owned.CustomerId=f.Customer;await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(owned));
 });
 [PostgreSqlFact]public Task User_identity_customer_selector_uses_user_management_permission_without_exposing_business_details()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var manager=await GroupUser(f,"identity-manager",[new("system.user",DataScope.All)]);var service=new WorkspaceService(new FixedUser(manager.Id),f.Db);Assert.Equal(f.Customer,Assert.Single((await service.CustomerAccountOptionsAsync(new(){Search="AGENT-C"})).Items).Id);await Assert.ThrowsAsync<RuleViolation>(()=>service.CustomerAsync(f.Customer));var customer=await f.Workspace.CustomerAsync(f.Customer);customer.Active=false;await f.Workspace.SaveCustomerAsync(customer);Assert.Empty((await service.CustomerAccountOptionsAsync(new())).Items);
 });
 [PostgreSqlFact]public Task Self_service_password_change_verifies_current_password_and_ends_every_session()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var auth=new AuthenticationService(f.Db);var session=(await auth.LoginAsync("admin","long-test-password"))!.Value;
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.ChangePasswordAsync("wrong-current-password","rotated-test-password"));
  Assert.Contains("当前密码不正确",(await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.ChangePasswordAsync("long-test-password-","rotated-test-password"))).Message);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.ChangePasswordAsync("long-test-password","short"));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.ChangePasswordAsync("long-test-password",new string('x',129)));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.ChangePasswordAsync("long-test-password","long-test-password"));
  Assert.True(await auth.IsActiveAsync(f.User,session.Version));Assert.Equal(session.Version,await f.Sql.ExecuteScalarAsync<long>("SELECT version FROM users WHERE id=@user",new{user=f.User}));
  await f.Workspace.ChangePasswordAsync("long-test-password","rotated-test-password");
  Assert.False(await auth.IsActiveAsync(f.User,session.Version));Assert.Null(await auth.LoginAsync("admin","long-test-password"));
  var rotated=(await auth.LoginAsync("admin","rotated-test-password"))!.Value;Assert.True(await auth.IsActiveAsync(f.User,rotated.Version));
  // The audit row keeps the protected projection and never the credential, not even for the rejected attempts.
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='password.change'"));
  Assert.Contains("修改登录密码",await f.Sql.ExecuteScalarAsync<string>("SELECT safe_details FROM audit_log WHERE action='password.change'"));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE details LIKE '%test-password%'"));
 });
 [PostgreSqlFact]public Task Password_rule_is_shared_by_admin_reset_and_self_service_and_never_trims_input()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var role=new RoleInfo{Name="改密验收角色",Grants=[new("knowledge.view",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);
  // Surrounding spaces belong to the credential: the rule only bounds length, so it is stored and verified raw.
  var user=new UserEdit{Login="rotate-reader",Name="改密用户",Password="  spaced-test-password  ",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);
  var auth=new AuthenticationService(f.Db);Assert.NotNull(await auth.LoginAsync(user.Login,"  spaced-test-password  "));
  var self=new WorkspaceService(new FixedUser((await f.Workspace.UsersAsync()).Single(u=>u.Login=="rotate-reader").Id),f.Db);
  await Assert.ThrowsAsync<RuleViolation>(()=>self.ChangePasswordAsync("spaced-test-password","another-test-password"));
  Assert.Contains("至少 12 位",(await Assert.ThrowsAsync<RuleViolation>(()=>self.ChangePasswordAsync("  spaced-test-password  ","short"))).Message);
  Assert.Contains("与当前密码相同",(await Assert.ThrowsAsync<RuleViolation>(()=>self.ChangePasswordAsync("  spaced-test-password  ","  spaced-test-password  "))).Message);
  await self.ChangePasswordAsync("  spaced-test-password  ","another-test-password");Assert.Null(await auth.LoginAsync(user.Login,"  spaced-test-password  "));Assert.NotNull(await auth.LoginAsync(user.Login,"another-test-password"));
  var reset=EditAccount((await f.Workspace.UsersAsync()).Single(u=>u.Login=="rotate-reader"));reset.Password="short";
  Assert.Contains("至少 12 位",(await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(reset))).Message);
 });
}
