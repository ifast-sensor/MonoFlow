using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
// 额度按账号控制：一个人的失控循环不能花掉别人的预算；重置只挪窗口，不擦账本。
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Model_latency_counts_turns_once_and_filters_before_paging()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var a=await f.Db.RunAsync(db=>db.ActorAsync(f.User));
  var version=(await f.Db.RunAsync(db=>db.ActiveModelVersionAsync(a.CompanyId)))!.Value;
  var chat=await f.Agent.CreateAsync();
  await f.Db.RunBusinessAsync(async db=>{
   for(int i=1;i<=21;i++){
    var turn=Guid.NewGuid();
    await db.StartAgentTurnAsync(a,new(){Id=turn,ConversationId=chat,AuthorId=a.Id,ExecutorUserId=a.Id,Input="查询",PolicyJson="{}"},120);
    for(int round=1;round<=2;round++)
     await db.RecordModelObservationAsync(a,turn,round,version,new ModelObservation(Guid.NewGuid(),"fixture",$"{i}-{round}",0,10,5,2),"");
    await db.AppendAgentToolResultAsync(a,new(){TurnId=turn,Round=1,Tool="search_tools"});
    await db.AppendAgentToolResultAsync(a,new(){TurnId=turn,Round=2,Tool="search_products"});
    await db.AppendAgentToolResultAsync(a,new(){TurnId=turn,Round=3,Tool="search_orders"});
    await db.FinishAgentTurnAsync(a,turn,i==21?"failed":"ready","完成","");
    await db.AppendAgentEventAsync(a,new(turn,1,3,"tool_completed","search_orders","","completed"));
    await db.AppendAgentEventAsync(a,new(turn,2,2,"tool_completed","search_products","","completed"));
    await db.AppendAgentEventAsync(a,new(turn,3,2,i==21?"failed":"completed","","",""));
   }
   return true;
  });
  await f.Sql.ExecuteAsync("""
   UPDATE agent_turn_events e SET created_at=t.created_at+(split_part(o.response_id,'-',1)::int * interval '1 second')
   FROM agent_turns t JOIN model_observations o ON o.turn_id=t.id AND o.round=1
   WHERE e.turn_id=t.id AND t.conversation_id=@chat
   """,new{chat});
  var filter=new ModelUsageQuery{Search="search_orders",PageSize=10,Page=2};
  Assert.Equal(42,(await f.Workspace.ModelUsagePageAsync(filter)).Total);
  var stats=await f.Workspace.ModelLatencyAsync(filter);
  Assert.Equal(2,stats.Count);Assert.Null(stats[0].Tool);Assert.Equal("search_products",stats[1].Tool);
  Assert.All(stats,m=>{Assert.Equal(20,m.Turns);Assert.Equal(10000,m.P50Ms);Assert.Equal(19000,m.P95Ms);Assert.Equal(2,m.AverageRounds);});
  Assert.Empty(await f.Workspace.ModelLatencyAsync(new(){Search="no-match"}));
  var peer=await GroupUser(f,"other-latency",[]);
  Assert.Empty(await new WorkspaceService(new FixedUser(peer.Id),f.Db).ModelLatencyAsync(new()));
  var first=await f.Sql.QuerySingleAsync<Guid>("SELECT id FROM agent_turns WHERE conversation_id=@chat ORDER BY created_at,id LIMIT 1",new{chat});
  await f.Agent.DeleteExchangeAsync(chat,first);
  Assert.Equivalent(stats,await f.Workspace.ModelLatencyAsync(filter),strict:true);
  await f.Agent.DeleteAsync(chat);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results r JOIN agent_turns t ON t.id=r.turn_id WHERE t.conversation_id=@chat",new{chat}));
  Assert.Equal(42,(await f.Workspace.ModelUsagePageAsync(filter)).Total);
  Assert.Equivalent(stats,await f.Workspace.ModelLatencyAsync(filter),strict:true);
  // 旧版已删除回合只有事件，完成顺序与并行调用顺序可能不同。
  await f.Sql.ExecuteAsync("UPDATE agent_turns SET policy_json='{}' WHERE id=@first",new{first});
  Assert.Equivalent(stats,await f.Workspace.ModelLatencyAsync(filter),strict:true);
  Assert.Equivalent(stats,await f.Workspace.ModelLatencyAsync(new()),strict:true);
 });
 [PostgreSqlFact]public Task Model_quota_limits_resets_and_keeps_the_observation_ledger_per_account()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var admin=await f.Db.RunAsync(db=>db.ActorAsync(f.User));
  var version=(await f.Db.RunAsync(db=>db.ActiveModelVersionAsync(admin.CompanyId)))!.Value;
  var colleague=new UserEdit{Login="quota-peer",Name="同事",Password="long-test-password",Roles=[]};await f.Workspace.SaveUserAsync(colleague);
  var linked=new UserEdit{Login="quota-client",Name="客户账号",Password="long-test-password",UserType="customer",CustomerId=f.Customer};await f.Workspace.SaveUserAsync(linked);
  var users=await f.Workspace.UsersAsync();
  Assert.Equal(ModelQuotaDefaults.Internal,users.Single(u=>u.Login=="quota-peer").DailyTokenBudget);
  Assert.Equal(ModelQuotaDefaults.Customer,users.Single(u=>u.Login=="quota-client").DailyTokenBudget);
  var peerAgent=new AgentService(new FixedUser(colleague.Id),f.Db,new ProposalRequestModel(new Brain()));
  var peerChat=await peerAgent.CreateAsync();
  async Task Spend(Guid account,long tokens)=>await f.Db.RunBusinessAsync(async db=>{
   var a=await db.ActorAsync(account);var turn=Guid.NewGuid();
   await db.StartAgentTurnAsync(a,new(){Id=turn,ConversationId=peerChat,AuthorId=account,ExecutorUserId=account,Input="占用额度",PolicyJson="{}"},120);
   await db.RecordModelObservationAsync(a,turn,0,version,new ModelObservation(Guid.NewGuid(),"test","response-1",0,0,tokens,null),"");
   await db.FinishAgentTurnAsync(a,turn,"ready","已记账","");
   return true;
  });
  await Spend(colleague.Id,700_000);
  var view=await new WorkspaceService(new FixedUser(colleague.Id),f.Db).MyModelQuotaAsync();
  Assert.Equal(ModelQuotaDefaults.Internal,view.Budget);Assert.Equal(700_000,view.Used);Assert.Null(view.ResetAt);
  Assert.Equal(BusinessDate.Today,Assert.Single(view.Days).Day);Assert.Equal(700_000,Assert.Single(view.Days).Tokens);
  // 管理员自己的额度不受同事用量影响。
  Assert.Equal(0,(await f.Workspace.MyModelQuotaAsync()).Used);
  // 明细只回本人请求；窗口、搜索与越界页码都在服务层收敛。
  var peerService=new WorkspaceService(new FixedUser(colleague.Id),f.Db);
  var usage=await peerService.ModelUsagePageAsync(new ModelUsageQuery{Days=7});
  var row=Assert.Single(usage.Items);
  Assert.Equal(700_000,row.Tokens);Assert.Equal(700_000,row.PromptTokens);Assert.Null(row.CompletionTokens);
  Assert.Equal("response",row.Phase);Assert.Equal("completed",row.Status);Assert.Equal("占用额度",row.ConversationTitle);
  Assert.Single((await peerService.ModelUsagePageAsync(new ModelUsageQuery{Days=1})).Items);
  Assert.Empty((await peerService.ModelUsagePageAsync(new ModelUsageQuery{Days=30,Search="不存在的会话"})).Items);
  Assert.Equal(1,(await peerService.ModelUsagePageAsync(new ModelUsageQuery{Days=7,Page=99})).Page);
  Assert.Empty((await f.Workspace.ModelUsagePageAsync(new ModelUsageQuery{Days=30})).Items);
  Assert.Contains("时间范围",(await Assert.ThrowsAsync<RuleViolation>(()=>peerService.ModelUsagePageAsync(new ModelUsageQuery{Days=2}))).Message);
  var edit=EditAccount((await f.Workspace.UsersAsync()).Single(u=>u.Id==colleague.Id));
  edit.DailyTokenBudget=-1;Assert.Contains("每日模型额度",(await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveUserAsync(edit))).Message);
  edit.DailyTokenBudget=700_000;await f.Workspace.SaveUserAsync(edit);
  var failure=await Assert.ThrowsAsync<RuleViolation>(()=>peerAgent.SendAsync(peerChat,Guid.NewGuid(),"继续"));
  Assert.Equal("daily_token_budget",failure.Code);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_turns WHERE author_id=@id",new{id=colleague.Id}));
  var ledger=await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM model_observations WHERE user_id=@id",new{id=colleague.Id});
  await f.Workspace.ResetUserQuotaAsync(colleague.Id);
  var reset=await new WorkspaceService(new FixedUser(colleague.Id),f.Db).MyModelQuotaAsync();
  Assert.NotNull(reset.ResetAt);Assert.Equal(0,reset.Used);Assert.Equal(700_000,reset.Budget);
  Assert.Equal(ledger,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM model_observations WHERE user_id=@id",new{id=colleague.Id}));
  Assert.Equal(0,(await f.Workspace.UsersAsync()).Single(u=>u.Id==colleague.Id).QuotaUsed);
  await peerAgent.SendAsync(peerChat,Guid.NewGuid(),"继续");
  // 限额留在账号上：不带该字段的编辑（改名等）不能顺手改掉它。
  var rename=EditAccount((await f.Workspace.UsersAsync()).Single(u=>u.Id==colleague.Id));rename.Name="同事改名";rename.DailyTokenBudget=null;await f.Workspace.SaveUserAsync(rename);
  Assert.Equal(700_000,(await f.Workspace.UsersAsync()).Single(u=>u.Id==colleague.Id).DailyTokenBudget);
  Assert.Contains("重置当日模型额度",await f.Sql.ExecuteScalarAsync<string>("SELECT safe_details FROM audit_log WHERE action='user.quota.reset'"));
 });
}
