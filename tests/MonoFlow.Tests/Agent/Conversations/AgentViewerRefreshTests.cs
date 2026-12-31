using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 // Count real reads; only the expiry test overrides the revision to isolate its clock boundary.
 sealed class ViewerReadCounter(IUnitOfWork inner):IUnitOfWork
 {
  public readonly ConcurrentDictionary<string,int> Calls=new();
  public string? Revision;
  IWorkspace Wrap(IWorkspace db){var proxy=DispatchProxy.Create<IWorkspace,AgentOptionalReadToolTests.ReadWorkspace>();((AgentOptionalReadToolTests.ReadWorkspace)proxy).Read=(name,args)=>{
   Calls.AddOrUpdate(name,1,(_,n)=>n+1);
   if(name==nameof(IWorkspace.AgentReadRevisionAsync)&&Revision is not null)return Task.FromResult(Revision);
   try{return typeof(IWorkspace).GetMethod(name)!.Invoke(db,args);}catch(TargetInvocationException ex)when(ex.InnerException is not null){System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();throw;}
  };return proxy;}
  public Task<T> QueryAsync<T>(Func<IWorkspace,Task<T>> action)=>inner.QueryAsync(db=>action(Wrap(db)));
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>inner.RunAsync(db=>action(Wrap(db)));
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>inner.RunBusinessAsync(db=>action(Wrap(db)));
 }
 [PostgreSqlFact]public Task Group_viewer_cost_is_linear_and_unchanged_polls_do_not_reload_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var people=new List<Guid>{f.User};
  for(var n=1;n<5;n++){var peer=await GroupUser(f,"viewer-"+n);await peer.Agent.SetPreferenceAsync("direct");people.Add(peer.Id);}
  foreach(var count in new[]{1,3,5})
  {
   var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"观看人数 "+count,people.Skip(1).Take(count-1).ToArray()));var turn=Guid.NewGuid();await f.Agent.SendAsync(group,turn,"直接回答");
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='running',deadline=now()+interval '2 minutes',guard_json=@guard WHERE id=@turn",new{turn,guard=JsonSerializer.Serialize(new AgentGuard{Customers=[f.Customer]})});
   var counter=new ViewerReadCounter(f.Db);
   var services=people.Take(count).Select(id=>new AgentService(new FixedUser(id),counter,new ProposalRequestModel(f.Model))).ToArray();
   var views=new List<AgentConversationView>();
   foreach(var service in services)views.Add(await service.GetAsync(group,new()));
   Assert.All(views,v=>Assert.False(v.Turns.Single().ContentRestricted));
   // First viewer checks the audience once; following viewers each check themselves.
   Assert.Equal(2*count-1,counter.Calls[nameof(IWorkspace.CustomerAsync)]);
   Assert.Equal(count,counter.Calls[nameof(IWorkspace.AgentEventsAsync)]);
   for(var i=0;i<count;i++)for(var poll=0;poll<3;poll++)Assert.Same(views[i],await services[i].RefreshAsync(group,views[i],new()));
   Assert.Equal(count,counter.Calls[nameof(IWorkspace.AgentEventsAsync)]);
   Assert.Equal(count,counter.Calls[nameof(IWorkspace.AgentTurnsPageAsync)]);
   Assert.Equal(2*count-1,counter.Calls[nameof(IWorkspace.CustomerAsync)]);
   // A different scope/viewer cannot reuse another viewer's authorized view.
   var otherScope=new AgentService(new FixedUser(people[0]),counter,new ProposalRequestModel(f.Model));
   Assert.NotSame(views[0],await otherScope.RefreshAsync(group,views[0],new()));
   await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='ready' WHERE id=@turn",new{turn});
  }
 });
 [PostgreSqlFact]public Task Read_revision_ignores_other_databases_and_tracks_direct_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var view=await f.Agent.GetAsync(chat,new(),recoverExpired:false);
  var name="monoflow_revision_probe_"+Guid.NewGuid().ToString("N");await using var admin=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"));await admin.OpenAsync();await admin.ExecuteAsync($"CREATE DATABASE {name}");
  try{
   await using var other=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(admin.ConnectionString){Database=name,Pooling=false}.ConnectionString);await other.OpenAsync();await other.ExecuteAsync("CREATE TABLE revision_probe(id integer); INSERT INTO revision_probe VALUES(1)");
   Assert.Same(view,await f.Agent.RefreshAsync(chat,view,new(),recoverExpired:false));
   await f.Sql.ExecuteAsync("UPDATE agent_conversations SET title='本库写入后刷新' WHERE id=@chat",new{chat});var changed=await f.Agent.RefreshAsync(chat,view,new(),recoverExpired:false);Assert.NotSame(view,changed);Assert.Equal("本库写入后刷新",changed.Conversation.Title);
  }finally{await admin.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");}
 });
 [PostgreSqlFact]public Task Refresh_detects_committed_messages_role_revocation_and_member_removal()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var peer=await GroupUser(f,"refresh-peer");await peer.Agent.SetPreferenceAsync("direct");
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"刷新权限",[peer.Id]));var turn=Guid.NewGuid();await f.Agent.SendAsync(group,turn,"直接回答");
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET guard_json=@guard,answer='PROTECTED_CUSTOMER' WHERE id=@turn",new{turn,guard=JsonSerializer.Serialize(new AgentGuard{Customers=[f.Customer]})});
  var view=await peer.Agent.GetAsync(group,new());Assert.False(view.Turns.Single().ContentRestricted);
  await f.Agent.SendGroupMessageAsync(group,Guid.NewGuid(),"其他成员的新消息");
  var changed=await peer.Agent.RefreshAsync(group,view,new());Assert.NotSame(view,changed);Assert.Contains(changed.Turns,t=>t.Input=="其他成员的新消息");
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='customer.view' AND role_id IN (SELECT role_id FROM user_roles WHERE user_id=@Id)",new{peer.Id});
  var revoked=await peer.Agent.RefreshAsync(group,changed,new());var hidden=revoked.Turns.Single(t=>t.Id==turn);Assert.True(hidden.ContentRestricted);Assert.Empty(hidden.Answer);Assert.DoesNotContain(revoked.Events,e=>e.TurnId==turn);
  await f.Agent.RemoveMemberAsync(group,peer.Id);await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.RefreshAsync(group,revoked,new()));
 });
 [PostgreSqlFact]public Task Common_check_is_invalidated_by_source_scope_change_without_role_change()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var peer=await GroupUser(f,"source-scope",[new("customer.view",DataScope.Owner)]);await peer.Agent.SetPreferenceAsync("direct");
  await f.Sql.ExecuteAsync("UPDATE customers SET owner_id=@Id WHERE id=@Customer",new{peer.Id,f.Customer});
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"资料范围变化",[peer.Id]));var turn=Guid.NewGuid();await f.Agent.SendAsync(group,turn,"直接回答");
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='running',deadline=now()+interval '2 minutes',guard_json=@guard WHERE id=@turn",new{turn,guard=JsonSerializer.Serialize(new AgentGuard{Customers=[f.Customer]})});
  var owner=await f.Agent.GetAsync(group,new());var viewer=await peer.Agent.GetAsync(group,new());Assert.Equal("running",viewer.Turns.Single().State);
  await using(var pending=await f.Sql.BeginTransactionAsync()){
   await f.Sql.ExecuteAsync("UPDATE customers SET owner_id=@User WHERE id=@Customer",new{f.User,f.Customer},pending);
   // The token must notice a transaction that was already active when the view was read.
   owner=await f.Agent.GetAsync(group,new());Assert.Equal("running",owner.Turns.Single().State);
   await pending.CommitAsync();
  }
  var refreshed=await f.Agent.RefreshAsync(group,owner,new());Assert.Equal("failed",refreshed.Turns.Single().State);
  Assert.True((await peer.Agent.RefreshAsync(group,viewer,new())).Turns.Single().ContentRestricted);
 });
 [PostgreSqlFact]public Task Refresh_of_removed_source_preserves_conclusion_but_rechecks_current_scope()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var id=await IndexedKnowledge(f,"刷新引用来源","温度20℃",shared:true);var peer=await GroupUser(f,"refresh-source",[new("knowledge.view",DataScope.All)]);await peer.Agent.SetPreferenceAsync("direct");
  var probe=new HistoryProbe();probe.Plan(new HistoryRequest("search_knowledge",new{query="温度",productId=(Guid?)null}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(probe));
  var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"历史引用刷新",[peer.Id]));await agent.SendAsync(chat,Guid.NewGuid(),"查询温度");var before=await peer.Agent.GetAsync(chat,new());
  var document=await Knowledge(f).GetAsync(id);await Knowledge(f).ActAsync(new(id,document.Version,Guid.NewGuid(),"清理"),"remove");
  var removed=await peer.Agent.RefreshAsync(chat,before,new());Assert.All(removed.Turns,t=>Assert.False(t.ContentRestricted));Assert.Contains(removed.Turns,t=>t.UnavailableSources.Count>0);
  await f.Sql.ExecuteAsync("UPDATE knowledge_documents SET visibility='private' WHERE id=@id",new{id});
  var revoked=await peer.Agent.RefreshAsync(chat,removed,new());Assert.All(revoked.Turns,t=>Assert.True(t.ContentRestricted));Assert.Empty(revoked.Events);
 });
 [PostgreSqlFact]public Task Unchanged_revision_still_recovers_an_expired_running_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);f.Model.Mode="text";var chat=await f.Agent.CreateAsync();var turn=Guid.NewGuid();await f.Agent.SendAsync(chat,turn,"直接回答");
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET state='running',deadline=now()+interval '2 seconds' WHERE id=@turn",new{turn});
  var counter=new ViewerReadCounter(f.Db){Revision="unchanged"};var agent=new AgentService(new FixedUser(f.User),counter,new ProposalRequestModel(f.Model));
  var view=await agent.GetAsync(chat,new());Assert.Equal("running",view.Turns.Single().State);
  var wait=view.Turns.Single().Deadline-DateTime.UtcNow+TimeSpan.FromMilliseconds(50);if(wait>TimeSpan.Zero)await Task.Delay(wait);
  var recovered=await agent.RefreshAsync(chat,view,new());Assert.NotSame(view,recovered);Assert.Equal("failed",recovered.Turns.Single().State);Assert.NotEmpty(recovered.Turns.Single().Error);
 });
 [Fact]public async Task Concurrent_common_checks_share_one_task_but_failures_are_retried()
 {
  var checks=new AgentAudienceChecks();var release=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);var calls=0;
  Task<bool> Check(){Interlocked.Increment(ref calls);return release.Task;}
  var readers=Enumerable.Range(0,5).Select(_=>checks.CheckAsync("same-database-state",Check)).ToArray();Assert.Equal(1,calls);release.SetResult(true);Assert.All(await Task.WhenAll(readers),Assert.True);
  Assert.False(await checks.CheckAsync("changed-database-state",()=>Task.FromResult(false)));
  await Assert.ThrowsAsync<InvalidOperationException>(()=>checks.CheckAsync("retry",()=>Task.FromException<bool>(new InvalidOperationException())));
  Assert.True(await checks.CheckAsync("retry",()=>Task.FromResult(true)));
 }
}
