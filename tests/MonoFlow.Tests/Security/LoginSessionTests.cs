using Dapper;
using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 sealed class ExpireAfterTurnStart(Guid id):ITransactionalCurrentUser
 {
  int calls;public bool IsAutomation=>false;
  public Task<Guid> GetIdAsync()=>Interlocked.Increment(ref calls)==1?Task.FromResult(id):throw SessionErrors.Expired();
  public Task ValidateWithinAsync(IWorkspace workspace)=>Task.CompletedTask;
 }
 [PostgreSqlFact]public Task Login_session_failure_before_first_progress_closes_committed_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var turn=Guid.NewGuid();var progress=new List<AgentProgressEvent>();
  var agent=new AgentService(new ExpireAfterTurnStart(f.User),f.Db,f.Model);
  Assert.Equal("session_expired",(await Assert.ThrowsAsync<RuleViolation>(()=>agent.SendAsync(chat,turn,"核对资料",progress:item=>{progress.Add(item);return Task.CompletedTask;}))).Code);
  Assert.Empty(progress);Assert.Equal("failed",await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_turns WHERE id=@turn",new{turn}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_turn_events WHERE turn_id=@turn AND data::jsonb->>'Kind'='failed'",new{turn}));
 });
 [PostgreSqlFact]public Task Login_session_failure_preserves_already_confirmed_business_result()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();await f.Agent.SendAsync(chat,Guid.NewGuid(),"准备报价");var proposal=(await f.Agent.GetAsync(chat)).Proposals.Single();
  var brain=new BackgroundBrain();var sessions=new BackgroundSessions(f.User);await using var provider=BackgroundProvider(f,brain,sessions);var runs=provider.GetRequiredService<AgentRunService>();
  await runs.ConfirmAsync(new(f.User,f.SessionVersion),proposal);
  using(var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10)))
  {using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(10));while((await f.Agent.GetAsync(chat)).Proposals.Single().State=="pending")await timer.WaitForNextTickAsync(timeout.Token);}
  sessions.Active=false;brain.Release.TrySetResult();await WaitRun(runs,chat);
  var view=await f.Agent.GetAsync(chat);Assert.Equal("failed",view.Turns.Last().State);Assert.Equal("confirmed",view.Proposals.Single().State);Assert.NotNull(view.Proposals.Single().ResultId);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Login_session_survives_contact_quota_edit_but_not_password_reset()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var auth=new AuthenticationService(f.Db);var login=(await auth.LoginAsync("admin","long-test-password"))!.Value;
  var session=Guid.NewGuid();await auth.CreateSessionAsync(session,login.Id,login.Version,DateTimeOffset.UtcNow.AddHours(1));
  var edit=EditAccount((await f.Workspace.UsersAsync()).Single(u=>u.Id==f.User));edit.Name="更新显示名称";edit.Phone="12345";edit.DailyTokenBudget=1000000;
  await f.Workspace.SaveUserAsync(edit);
  Assert.True(await auth.IsActiveAsync(login.Id,login.Version));Assert.NotNull(await auth.SessionExpiryAsync(session,login.Id,login.Version));
  Assert.True((await f.Workspace.UsersAsync()).Single(u=>u.Id==f.User).Version>edit.Version);
  edit=EditAccount((await f.Workspace.UsersAsync()).Single(u=>u.Id==f.User));edit.Password="changed-test-password";await f.Workspace.SaveUserAsync(edit);
  Assert.Null(await auth.SessionExpiryAsync(session,login.Id,login.Version));Assert.Null(await auth.RenewSessionAsync(session,login.Id,login.Version,DateTimeOffset.UtcNow.AddHours(8)));
 });
 [PostgreSqlFact]public Task Login_session_renewal_updates_old_background_identity_and_logout_blocks_transaction()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var auth=new AuthenticationService(f.Db);var login=(await auth.LoginAsync("admin","long-test-password"))!.Value;
  var identity=new AgentRunIdentity(login.Id,login.Version){ExpiresAt=DateTimeOffset.UtcNow.AddMinutes(-1)};
  await auth.CreateSessionAsync(identity.SessionId,login.Id,login.Version,DateTimeOffset.UtcNow.AddMinutes(1));
  var renewed=await auth.RenewSessionAsync(identity.SessionId,login.Id,login.Version,DateTimeOffset.UtcNow.AddHours(8));
  using var services=new ServiceCollection().BuildServiceProvider();var user=new AgentRunUser(services,auth);user.Bind(identity);
  Assert.Equal(login.Id,await user.GetIdAsync());Assert.True(renewed>DateTimeOffset.UtcNow.AddHours(7));
  await using(var cleanup=await f.Sql.BeginTransactionAsync())
  {
   await f.Sql.ExecuteAsync("SELECT pg_advisory_xact_lock(723628152)",transaction:cleanup);
   Assert.Equal(login.Id,(await new WorkspaceService(user,f.Db).MeAsync().WaitAsync(TimeSpan.FromSeconds(2))).Id);
   await cleanup.RollbackAsync();
  }
  await auth.RevokeSessionAsync(identity.SessionId,login.Id);
  Assert.Equal("session_revoked",(await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunBusinessAsync(async db=>{await user.ValidateWithinAsync(db);return true;}))).Code);
  Assert.Equal("session_revoked",(await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.QueryAsync(async db=>{await user.ValidateWithinAsync(db);return true;}))).Code);
  Assert.Null(await auth.RenewSessionAsync(identity.SessionId,login.Id,login.Version,DateTimeOffset.UtcNow.AddHours(8)));
 });
 [PostgreSqlFact]public Task Login_session_cannot_be_renewed_after_expiry_or_by_another_user()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var auth=new AuthenticationService(f.Db);var login=(await auth.LoginAsync("admin","long-test-password"))!.Value;var id=Guid.NewGuid();
  await auth.CreateSessionAsync(id,login.Id,login.Version,DateTimeOffset.UtcNow.AddSeconds(-1));
  Assert.Null(await auth.RenewSessionAsync(id,login.Id,login.Version,DateTimeOffset.UtcNow.AddHours(8)));
  Assert.Equal("session_expired",(await Assert.ThrowsAsync<RuleViolation>(()=>SessionLifetime.ValidateAsync(new(login.Id,login.Version){SessionId=id},auth))).Code);
  Assert.Null(await auth.SessionExpiryAsync(id,Guid.NewGuid(),login.Version));
 });
 [PostgreSqlFact]public Task Login_session_cleanup_only_closes_owned_running_turn_and_is_idempotent()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new BackgroundBrain();var sessions=new BackgroundSessions(f.User);await using var provider=BackgroundProvider(f,brain,sessions);var runs=provider.GetRequiredService<AgentRunService>();
  var chat=await f.Agent.CreateAsync();await runs.SendAsync(new(f.User,f.SessionVersion),chat,new(Guid.NewGuid(),"核对资料",true,f.User,[]),false);
  var turn=runs.Status(chat)!.TurnId;
  await f.Db.RunBusinessAsync(async db=>{await db.FailOwnedAgentTurnAsync(Guid.NewGuid(),chat,turn,SessionErrors.Revoked().Message);return true;});
  Assert.Equal("running",await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_turns WHERE id=@turn",new{turn}));
  sessions.Active=false;brain.Release.TrySetResult();await WaitRun(runs,chat);
  Assert.Equal("failed",await f.Sql.ExecuteScalarAsync<string>("SELECT state FROM agent_turns WHERE id=@turn",new{turn}));
  Assert.Contains("登录状态已失效",await f.Sql.ExecuteScalarAsync<string>("SELECT error FROM agent_turns WHERE id=@turn",new{turn}));
  await f.Db.RunBusinessAsync(async db=>{await db.FailOwnedAgentTurnAsync(f.User,chat,turn,SessionErrors.Revoked().Message);return true;});
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_turn_events WHERE turn_id=@turn AND data::jsonb->>'Kind'='failed'",new{turn}));
 });
}
