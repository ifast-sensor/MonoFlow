using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Dapper;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 sealed class BackgroundBrain:IAgentModel
 {
  public readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public int Calls;public SynchronizationContext? Context;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {Context=SynchronizationContext.Current;Interlocked.Increment(ref Calls);await Release.Task.WaitAsync(token);return Final("后台处理完成，没有自动保存业务。");}
 }
 sealed class BackgroundSessions(Guid user):IAuthenticationService
 {
  public bool Active=true;public long Version;public Database Database=null!;
  public Task CreateSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires)=>new AuthenticationService(Database).CreateSessionAsync(id,userId,version,expires);
  public Task RevokeSessionAsync(Guid id,Guid userId)=>new AuthenticationService(Database).RevokeSessionAsync(id,userId);
  public Task<DateTimeOffset?> RenewSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires)=>new AuthenticationService(Database).RenewSessionAsync(id,userId,version,expires);
  public async Task<DateTimeOffset?> SessionExpiryAsync(Guid id,Guid userId,long version){
   if(!await IsActiveAsync(userId,version))return null;
   var auth=new AuthenticationService(Database);var expires=await auth.SessionExpiryAsync(id,userId,version);
   if(expires is not null)return expires;
   var created=DateTimeOffset.UtcNow.AddHours(1);await auth.CreateSessionAsync(id,userId,version,created);return created;
  }

  public HashSet<Guid> OtherUsers=[];
  public Task<bool> IsActiveAsync(Guid id,long version)=>Task.FromResult(Active&&(id==user&&version==Version||OtherUsers.Contains(id)&&version==1));
  public Task<(Guid Id,string Name,long Version)?> LoginAsync(string login,string password)=>throw new NotSupportedException();
 }
 static ServiceProvider BackgroundProvider(Fixture f,IAgentModel model,BackgroundSessions sessions,bool realSessions=false){sessions.Database=f.Db;sessions.Version=f.SessionVersion;return new ServiceCollection()
  .AddLogging().AddScoped(_=>new UiText(null!,null!,new LanguageNotifications(),null!,NullLogger<UiText>.Instance)).AddScoped<WeixinCardSummary>()
  .AddSingleton<IUnitOfWork>(f.Db).AddSingleton<IAuthenticationService>(realSessions?new AuthenticationService(f.Db):sessions).AddSingleton(model)
  .AddScoped<AgentRunUser>().AddScoped<ICurrentUser>(s=>s.GetRequiredService<AgentRunUser>()).AddScoped<AgentService>()
  .AddSingleton<Microsoft.Extensions.Logging.ILogger<AgentRunService>>(NullLogger<AgentRunService>.Instance).AddSingleton<AgentRunService>()
  .BuildServiceProvider(new ServiceProviderOptions{ValidateScopes=true});
 }
 static async Task WaitRun(AgentRunService runs,Guid chat,TimeSpan? maxWait=null)
 {
  using var timeout=new CancellationTokenSource(maxWait??TimeSpan.FromSeconds(10));using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(10));
  while(runs.Status(chat)?.Running==true)await timer.WaitForNextTickAsync(timeout.Token);
 }
 [PostgreSqlFact]public Task Background_runs_outlive_callers_allow_two_chats_and_stop_only_the_target()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new BackgroundBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};
  var chats=new[]{await f.Agent.CreateAsync(),await f.Agent.CreateAsync(),await f.Agent.CreateAsync()};var keys=new[]{Guid.NewGuid(),Guid.NewGuid()};
  await using(var caller=provider.CreateAsyncScope())
  {
   var original=SynchronizationContext.Current;Task accepted;
   try{SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());accepted=runs.SendAsync(identity,chats[0],new(keys[0],"第一个任务",true,f.User,[]),false);}
   finally{SynchronizationContext.SetSynchronizationContext(original);}
   await accepted;
  }
  await runs.SendAsync(identity,chats[1],new(keys[1],"第二个任务",true,f.User,[]),false);
  Assert.All(chats.Take(2),c=>Assert.True(runs.Status(c)!.Running));
  await runs.SendAsync(identity,chats[0],new(keys[0],"第一个任务",true,f.User,[]),false); // A delivery retry attaches to the same run.
  var capacity=await Assert.ThrowsAsync<RuleViolation>(()=>runs.SendAsync(identity,chats[2],new(Guid.NewGuid(),"第三个任务",true,f.User,[]),false));Assert.Contains("两个会话",capacity.Message);Assert.Empty((await f.Agent.GetAsync(chats[2])).Turns);
  var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"普通群聊",[]));await runs.SendAsync(identity,group,new(Guid.NewGuid(),"普通消息不占模型名额",false,f.User,[]),true);Assert.False((await f.Agent.GetAsync(group)).Turns.Single().InvokeAgent);
  await Assert.ThrowsAsync<RuleViolation>(()=>runs.StopAsync(new(Guid.NewGuid(),1),chats[0]));Assert.True(runs.CanStop(chats[0],f.User));
  await runs.StopAsync(identity,chats[0]);Assert.False(runs.IsRunning(chats[0]));Assert.Equal("failed",(await f.Agent.GetAsync(chats[0])).Turns.Single().State);Assert.True(runs.Status(chats[1])!.Running);
  Action<Guid,AgentProgressEvent> detached=(_,_)=>throw new ObjectDisposedException("page");runs.Progress+=detached;brain.Release.TrySetResult();await WaitRun(runs,chats[1]);runs.Progress-=detached;
  Assert.Equal("ready",(await f.Agent.GetAsync(chats[1])).Turns.Single().State);Assert.Null(brain.Context);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Background_failed_final_write_releases_conversation_for_the_next_message()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var brain=new BackgroundBrain();brain.Release.TrySetResult();
  await using var provider=BackgroundProvider(f,brain,new(f.User));
  var runs=provider.GetRequiredService<AgentRunService>();var identity=GroupIdentity(f.User,f.SessionVersion);
  var chat=await f.Agent.CreateAsync();var first=Guid.NewGuid();
  await f.Sql.ExecuteAsync("""
   CREATE FUNCTION reject_ready_turn() RETURNS trigger LANGUAGE plpgsql AS $$
   BEGIN RAISE EXCEPTION 'test final write failure'; END $$;
   CREATE TRIGGER reject_ready_turn BEFORE UPDATE OF state ON agent_turns
    FOR EACH ROW WHEN (NEW.state='ready') EXECUTE FUNCTION reject_ready_turn();
   """);
  await runs.SendAsync(identity,chat,new(first,"检查资料",true,f.User,[]),false);
  await WaitRun(runs,chat);
  var stopped=Assert.Single((await f.Agent.GetAsync(chat,recoverExpired:false)).Turns);
  Assert.Equal("failed",stopped.State);Assert.True(stopped.Deadline>DateTime.UtcNow);
  await f.Sql.ExecuteAsync("DROP TRIGGER reject_ready_turn ON agent_turns");
  var next=Guid.NewGuid();await runs.SendAsync(identity,chat,new(next,"继续",true,f.User,[]),false);
  await WaitRun(runs,chat);
  Assert.Equal("ready",(await f.Agent.GetAsync(chat)).Turns.Single(t=>t.Id==next).State);
 });
 [PostgreSqlFact]public Task Background_busy_rejection_is_reported_once_without_leaving_a_stale_status()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();
  var brain=new LiveInputBrain();var previous=new AgentService(new FixedUser(f.User),f.Db,brain);
  var work=previous.SendAsync(chat,Guid.NewGuid(),"核对资料");
  await using var provider=BackgroundProvider(f,new BackgroundBrain(),new(f.User));
  var runs=provider.GetRequiredService<AgentRunService>();
  try{
   await brain.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
   var busy=await Assert.ThrowsAsync<RuleViolation>(()=>runs.SendAsync(GroupIdentity(f.User,f.SessionVersion),chat,new(Guid.NewGuid(),"继续",true,f.User,[]),false));
   Assert.Equal("agent_busy",busy.Code);
  }finally{brain.Release.TrySetResult();await work;}
  await WaitRun(runs,chat);Assert.Equal("",runs.Status(chat)!.Error);
 });
 [PostgreSqlFact]public Task Background_shared_outbox_delivery_keeps_acknowledged_work_running_after_disposal()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new BackgroundBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));
  var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};
  var chat=await f.Agent.CreateAsync();var key=Guid.NewGuid();
  using(var outbox=new ConversationOutbox()){
   var message=outbox.Add(chat,f.User,"",false,new(key,"检查模板字段",true,f.User,[]),[]);
   outbox.Schedule(message,(pending,token)=>outbox.DeliverAsync(pending,f.Agent,runs,()=>Task.FromResult(identity),token));
   await outbox.WhenIdleAsync(chat,f.User);
   Assert.True(message.Accepted);Assert.Null(message.Error);Assert.True(runs.IsRunning(chat));Assert.Equal(key,Assert.Single((await f.Agent.GetAsync(chat)).Turns).Id);
  }
  Assert.True(runs.IsRunning(chat));brain.Release.TrySetResult();await WaitRun(runs,chat);
  Assert.Equal("ready",Assert.Single((await f.Agent.GetAsync(chat)).Turns).State);
 });
 [PostgreSqlFact]public Task Background_confirmation_reserves_capacity_and_preserves_saved_result_when_continuation_stops()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var proposalChat=await f.Agent.CreateAsync();await f.Agent.SendAsync(proposalChat,Guid.NewGuid(),"准备报价");var proposal=(await f.Agent.GetAsync(proposalChat)).Proposals.Single();
  var brain=new BackgroundBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};var first=await f.Agent.CreateAsync();var second=await f.Agent.CreateAsync();
  await runs.SendAsync(identity,first,new(Guid.NewGuid(),"任务一",true,f.User,[]),false);await runs.SendAsync(identity,second,new(Guid.NewGuid(),"任务二",true,f.User,[]),false);
  await Assert.ThrowsAsync<RuleViolation>(()=>runs.ConfirmAsync(identity,proposal));Assert.Equal("pending",(await f.Agent.GetAsync(proposalChat)).Proposals.Single().State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await runs.StopAsync(identity,first);await WaitRun(runs,first);await runs.ConfirmAsync(identity,proposal);
  using(var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10)))
  {using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(10));while((await f.Agent.GetAsync(proposalChat)).Proposals.Single().State=="pending")await timer.WaitForNextTickAsync(timeout.Token);}
  Assert.Equal("confirmed",(await f.Agent.GetAsync(proposalChat)).Proposals.Single().State);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await runs.StopAsync(identity,proposalChat);await WaitRun(runs,proposalChat);var view=await f.Agent.GetAsync(proposalChat);Assert.Equal("failed",view.Turns.Last().State);Assert.Equal("confirmed",view.Proposals.Single().State);Assert.NotNull(view.Proposals.Single().ResultId);
  brain.Release.TrySetResult();await WaitRun(runs,second);
 });
 [PostgreSqlFact]public Task Background_uploads_are_committed_before_ack_and_background_identity_rechecks_sessions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new BackgroundBrain();var sessions=new BackgroundSessions(f.User);await using var provider=BackgroundProvider(f,brain,sessions);var runs=provider.GetRequiredService<AgentRunService>();var identity=new AgentRunIdentity(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)};
  var chat=await f.Agent.CreateAsync();var bytes=Encoding.UTF8.GetBytes("后台附件验证");var staged=await FileUploadStaging.StageAsync("test.txt",bytes.Length,new MemoryStream(bytes));
  try
  {
   await runs.SendAsync(identity,chat,new(Guid.NewGuid(),"核对附件",true,f.User,[new(Guid.NewGuid(),staged.Name,staged.Size,staged.Sha256,()=>File.OpenRead(staged.Path))]),false);FileUploadStaging.Delete(staged);
   var view=await f.Agent.GetAsync(chat);Assert.Equal(staged.Sha256,Assert.Single(Assert.Single(view.Turns).Attachments).Sha256);Assert.True(runs.Status(chat)!.Running);
   var other=await f.Agent.CreateAsync();await Assert.ThrowsAsync<RuleViolation>(()=>runs.SendAsync(new(f.User,0),other,new(Guid.NewGuid(),"失效登录",true,f.User,[]),false));Assert.Empty((await f.Agent.GetAsync(other)).Turns);
   sessions.Active=false;brain.Release.TrySetResult();await WaitRun(runs,chat);Assert.Contains("登录状态已失效",runs.Status(chat)!.Error);
  }
  finally{FileUploadStaging.Delete(staged);}
 });
 [PostgreSqlFact]public Task Background_host_shutdown_stops_execution_without_auto_confirming()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new BackgroundBrain();await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();var chat=await f.Agent.CreateAsync();
  await runs.SendAsync(new(f.User,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)},chat,new(Guid.NewGuid(),"服务停止验收",true,f.User,[]),false);
  using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await runs.StopAsync(timeout.Token);
  Assert.False(runs.Status(chat)!.Running);Assert.Equal("failed",(await f.Agent.GetAsync(chat)).Turns.Single().State);Assert.Empty((await f.Agent.GetAsync(chat)).Proposals);
 });
 [PostgreSqlFact]public Task Automation_worker_waits_for_final_execution_even_without_an_active_login_session()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new BackgroundBrain();await using var provider=BackgroundProvider(f,brain,new(f.User){Active=false});var runs=provider.GetRequiredService<AgentRunService>();
  var service=new AgentScheduledTaskService(new FixedUser(f.User),f.Db);var id=await SaveAutomation(service);var run=await service.RunNowAsync(id,Guid.NewGuid());
  using var worker=new AgentScheduleWorker(f.Db,runs,NullLogger<AgentScheduleWorker>.Instance);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
  await worker.StartAsync(timeout.Token);
  try{
   using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(20));while(brain.Calls==0)await timer.WaitForNextTickAsync(timeout.Token);
   var running=await service.GetRunAsync(run);Assert.Equal("running",running.State);Assert.Null(running.FinishedAt);Assert.True(runs.Status(running.ConversationId!.Value)!.Running);
   brain.Release.TrySetResult();while((await service.GetRunAsync(run)).State=="running")await timer.WaitForNextTickAsync(timeout.Token);
   // This scripted reply carries no tool result on purpose, so the evidence rule ends the run as failed;
   // what the test pins is that the worker still ran it to a terminal state without a login session.
   var done=await service.GetRunAsync(run);Assert.Equal("failed",done.State);Assert.Contains("没有查证",done.Summary);Assert.Empty(await f.Agent.ListAsync());
  }finally{brain.Release.TrySetResult();await worker.StopAsync(timeout.Token);await runs.StopAsync(timeout.Token);}
 });

}
