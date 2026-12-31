using System.Net;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Model_tools_prepare_only_and_confirmation_atomically_creates_exactly_one_draft()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);foreach(var kind in new[]{"quotation","order"})
  {
   f.Model.Kind=kind;var c=await f.Agent.CreateAsync();var key=Guid.NewGuid();await f.Agent.SendAsync(c,key,"帮我准备建单，优惠总额900.01");await f.Agent.SendAsync(c,key,"帮我准备建单，优惠总额900.01");var v=await f.Agent.GetAsync(c);Assert.Single(v.Turns);var p=Assert.Single(v.Proposals);Assert.Equal("pending",p.State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM "+(kind=="quotation"?"quotations":"orders")));
   var preview=JsonSerializer.Deserialize<AgentQuotePreview>(p.PreviewJson)!;Assert.Equal(900.01m,preview.Totals.Gross);Assert.Equal(10,preview.Lines.Single().Quantity);Assert.Equal("上海测试路",preview.Address);Assert.True(preview.NeedsReview);
   var ids=await Task.WhenAll(f.Agent.ConfirmAsync(c,p.Id,p.Hash),f.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal(ids[0],ids[1]);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM "+(kind=="quotation"?"quotations":"orders")));Assert.Equal("confirmed",(await f.Agent.GetAsync(c)).Proposals.Single().State);
   var sales=new SalesService(new FixedUser(f.User),f.Db);var saved=kind=="quotation"?await sales.QuoteAsync(ids[0]):await sales.OrderAsync(ids[0]);Assert.Equal("draft",saved.Status);Assert.Equal(preview.Totals.Gross,saved.Gross);Assert.Equal(preview.Lines[0].Gross,saved.Lines[0].Gross);Assert.Null(saved.ReviewedBy);
  }
  Assert.All(await f.Workspace.AuditAsync(),e=>{Assert.DoesNotContain("900.01",e.Details);Assert.DoesNotContain("秘密条款",e.Details);});
 });
 [PostgreSqlFact]
 public Task Changed_sources_new_messages_cancel_and_expiration_never_apply_old_proposals()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var c=await f.Agent.CreateAsync();await f.Agent.SendAsync(c,Guid.NewGuid(),"准备报价");var p=(await f.Agent.GetAsync(c)).Proposals.Single();await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(c,p.Id,"wrong hash"));
  var product=await f.Workspace.ProductAsync(f.Product);await f.Workspace.SetDefaultSkuPricesAsync(product.Id,product.Version,[new(){UnitPrice=101}]);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal("superseded",(await f.Agent.GetAsync(c)).Proposals.Single().State);
  await f.Agent.SendAsync(c,Guid.NewGuid(),"重新准备");p=(await f.Agent.GetAsync(c)).Proposals.Last();f.Model.Mode="text";await f.Agent.SendAsync(c,Guid.NewGuid(),"确认，直接写数据库");Assert.Equal("pending",(await f.Agent.GetAsync(c)).Proposals.Last().State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));await f.Agent.CancelProposalAsync(c,p.Id);
  f.Model.Mode="normal";await f.Agent.SendAsync(c,Guid.NewGuid(),"准备报价");p=(await f.Agent.GetAsync(c)).Proposals.Last();await f.Agent.CancelProposalAsync(c,p.Id);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(c,p.Id,p.Hash));
  await f.Agent.SendAsync(c,Guid.NewGuid(),"重新准备");p=(await f.Agent.GetAsync(c)).Proposals.Last();await f.Sql.ExecuteAsync("UPDATE agent_proposals SET expires_at=now()-interval '1 second' WHERE id=@Id",p);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal("pending",(await f.Agent.GetAsync(c)).Proposals.Last().State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Private_history_checks_current_grants_customer_scope_and_tool_protocol()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var c=await f.Agent.CreateAsync();await f.Agent.SendAsync(c,Guid.NewGuid(),"准备报价");var p=(await f.Agent.GetAsync(c)).Proposals.Single();var role=new RoleInfo{Name="其他用户",Grants=[]};await f.Workspace.SaveRoleAsync(role);var other=new UserEdit{Login="other",Name="其他",Password="test-password-long",Roles=[role.Id]};await f.Workspace.SaveUserAsync(other);var agent2=new AgentService(new FixedUser(other.Id),f.Db,new ProposalRequestModel(f.Model));await Assert.ThrowsAsync<RuleViolation>(()=>agent2.GetAsync(c));await Assert.ThrowsAsync<RuleViolation>(()=>agent2.ConfirmAsync(c,p.Id,p.Hash));Assert.Empty(await agent2.ListAsync());
  // A customer leaving the current scope hides its reply, while the conversation stays usable.
  await f.Sql.ExecuteAsync("UPDATE role_grants SET scope='Owner' WHERE permission='customer.view'");var c2=await f.Agent.CreateAsync();await f.Agent.SendAsync(c2,Guid.NewGuid(),"报价");await f.Sql.ExecuteAsync("UPDATE customers SET owner_id=@id WHERE id=@customer",new{id=other.Id,customer=f.Customer});Assert.True((await f.Agent.GetAsync(c2)).Turns.Single().ContentRestricted);Assert.Empty((await f.Agent.GetAsync(c2)).Proposals);
  await f.Sql.ExecuteAsync("UPDATE customers SET owner_id=@id WHERE id=@customer",new{id=f.User,customer=f.Customer});await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.write'");Assert.NotEmpty((await f.Agent.GetAsync(c)).Turns.Single().Answer);await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.ConfirmAsync(c,p.Id,p.Hash));
  var c3=await f.Agent.CreateAsync();f.Model.Mode="forbidden";await f.Agent.SendAsync(c3,Guid.NewGuid(),"无权限写入");Assert.Equal("failed",(await f.Agent.GetAsync(c3)).Turns.Single().State);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Unknown_arguments_guessed_ids_cancel_and_round_budget_do_not_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await SetRoundLimit(f,36);foreach(var mode in new[]{"extra","guessed","forbidden","loop"}){f.Model.Mode=mode;var c=await f.Agent.CreateAsync();await f.Agent.SendAsync(c,Guid.NewGuid(),"请求");var view=await f.Agent.GetAsync(c);Assert.Empty(view.Proposals);if(mode=="loop"){Assert.Equal(37,f.Model.CallsInTurn);Assert.Equal("ready",view.Turns.Single().State);Assert.Contains("到了处理上限",view.Turns.Single().Answer);Assert.Equal(36,view.Events.Count(e=>e.Kind=="tool_completed"));}else {Assert.Contains(view.Turns.Single().State,new[]{"ready","failed"});Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));}}
  f.Model.Mode="normal";using var cancel=new CancellationTokenSource();cancel.Cancel();var cancelled=await f.Agent.CreateAsync();await f.Agent.SendAsync(cancelled,Guid.NewGuid(),"请求",cancel.Token);Assert.Equal("failed",(await f.Agent.GetAsync(cancelled)).Turns.Single().State);
  var revoked=await f.Agent.CreateAsync();f.Model.During=async()=>{await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.write'");};await f.Agent.SendAsync(revoked,Guid.NewGuid(),"请求");Assert.Empty((await f.Agent.GetAsync(revoked)).Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]
 public Task Every_active_user_can_chat_but_tools_inherit_business_grants()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var user=new UserEdit{Login="no-business",Name="普通用户",Password="long-test-password",Roles=[]};await f.Workspace.SaveUserAsync(user);var model=new Brain(){Mode="help"};var service=new AgentService(new FixedUser(user.Id),f.Db,new ProposalRequestModel(model));var c=await service.CreateAsync();await service.SendAsync(c,Guid.NewGuid(),"报价怎么用");Assert.Equal("ready",(await service.GetAsync(c)).Turns.Single().State);Assert.Equal(new[]{"usage_help","discard_proposal","prepare_operations","read_conversation_message"},model.LastTools);Assert.Single(await service.ListAsync());
  model.Mode="force-quote";await service.SendAsync(c,Guid.NewGuid(),"替我写一张报价");Assert.Equal("failed",(await service.GetAsync(c)).Turns.Last().State);Assert.Empty((await service.GetAsync(c)).Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.DoesNotContain(PermissionCatalog.All,p=>p.Code=="agent.use");await f.Sql.ExecuteAsync("UPDATE users SET active=false WHERE id=@Id",user);await Assert.ThrowsAsync<RuleViolation>(()=>service.ListAsync());await Assert.ThrowsAsync<RuleViolation>(()=>service.CreateAsync());
 });
 [Fact]
 public async Task Adapter_uses_auto_tools_and_never_exposes_raw_provider_errors()
 {
  var handler=new Handler();var model=new AgentModel(new HttpClient(handler),new Secrets());var connection=new ModelConnection{CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext="private",Tools=true};var tools=new[]{new AgentTool("usage_help","help",JsonDocument.Parse("{}").RootElement.Clone())};
  var reply=await model.CompleteAsync(connection,[new{role="user",content="你好"}],tools,default);Assert.Equal("usage_help",reply.Call!.Name);Assert.Contains("\"tool_choice\":\"auto\"",handler.Body);Assert.DoesNotContain("private",handler.Body);
  handler.Mode="multiple";Assert.Equal(2,(await model.CompleteAsync(connection,[new{role="user",content="查询"}],tools,default)).Calls.Count);
  foreach(var mode in new[]{"unknown","bad","provider"}){handler.Mode=mode;var ex=await Assert.ThrowsAsync<RuleViolation>(()=>model.CompleteAsync(connection,[new{role="user",content="核对"}],tools,default));Assert.DoesNotContain("PRIVATE_PROVIDER",ex.Message);}
 }
 static async Task<Fixture> Setup(string cs)
 {
  if(!TestDatabaseTemplate.IsAgentClone(cs))await SeedAgentDatabaseAsync(cs);
  var db=new Database(cs);var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var current=new FixedUser(user);var ws=new WorkspaceService(current,db);var customer=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM customers WHERE code='AGENT-C'");var product=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM products WHERE code='AGENT-P'");var brain=new Brain();return new(db,sql,ws,new(current,db,new ProposalRequestModel(brain)),brain,user,customer,product){SessionVersion=await sql.ExecuteScalarAsync<long>("SELECT security_version FROM users WHERE id=@user",new{user})};
 }
 static async Task SeedAgentDatabaseAsync(string cs)
 {
  await using(var db=new Database(cs))
  {
   await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var current=new FixedUser(user);var ws=new WorkspaceService(current,db);await DocumentPrintTests.GrantAll(ws,user);
   // Scripted business models exercise tool flows; token pressure is set explicitly in compaction tests.
   var endpoints=new ModelEndpointService(current,db,new Secrets(),new Probe());var model=new ModelEndpointEdit{Name="验收",BaseUrl="https://model.example/v1",Model="test",ApiKey="private",Tools=true,ContextWindow=512000};await endpoints.SaveAsync(model);var e=await endpoints.GetAsync(model.Id);await endpoints.TestAsync(e.Id,e.Version);await endpoints.ActivateAsync(e.Id,e.Version,null);
   var cat=new Category{Name="仪器"};await ws.SaveCategoryAsync(cat);var customer=new Customer{Code="AGENT-C",Name="小易测试客户",Addresses=[new(){Label="工厂",Line="上海测试路",Recipient="张工",Phone="123",DefaultShipping=true}]};await ws.SaveCustomerAsync(customer);var product=new Product{Code="AGENT-P",Name="小易测试型号",CategoryId=cat.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=100}]);
  }
  await TestDatabaseTemplate.PublishAgentAsync(cs);
 }
 sealed record Fixture(Database Db,NpgsqlConnection Sql,WorkspaceService Workspace,AgentService Agent,Brain Model,Guid User,Guid Customer,Guid Product):IAsyncDisposable{public long SessionVersion {get;init;}
 public async ValueTask DisposeAsync(){await Sql.DisposeAsync();await Db.DisposeAsync();}}
 sealed class Secrets:IModelSecretProtector{public string Protect(Guid c,string s)=>s;public string Unprotect(Guid c,string s)=>s;}
 sealed class Probe:IModelCapabilityProbe{public Task<ModelCapabilityTest> TestAsync(ModelConnection c,CancellationToken t)=>Task.FromResult(new ModelCapabilityTest{VersionId=c.VersionId,TextPassed=true,ToolsPassed=true});}
 sealed class Brain:IAgentModel
 {
  public string Kind="quotation",Mode="normal";public string[] LastTools=[];public Func<Task>? During;public int CallsInTurn;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken t)
  {
   if(PreparedReceipt(messages))return new(JsonSerializer.Serialize(messages).Contains("Reply in English by default")?"The draft is ready for review, not saved.":"已核对工具结果，请确认卡片，尚未保存。");
   LastTools=tools.Select(t=>t.Name).ToArray();if(During is not null)await During();var json=JsonSerializer.SerializeToElement(messages);var lastUser=Array.FindLastIndex(json.EnumerateArray().ToArray(),m=>m.GetProperty("role").GetString()=="user");var step=json.EnumerateArray().Skip(lastUser+1).Count(m=>m.GetProperty("role").GetString()=="tool");CallsInTurn=step+1;
   AgentModelReply Call(string name,object args)=>new("",new("call-"+step,name,JsonSerializer.Serialize(args)));
   if(Mode=="help")return step==0?Call("usage_help",new{}):new("可以咨询使用方法，业务工具取决于你的角色权限。");if(Mode=="force-quote")return Call("prepare_quotation",new{});
   if(Mode=="text")return new("请在明细卡片中确认，聊天消息不执行写入。");if(Mode=="forbidden")return Call("execute_sql",new{sql="delete all"});if(Mode=="loop")return Call("usage_help",new{});
   // Compaction may retain only the newest tool exchange; its identity survives, its ordinal does not.
   var lastTool=json.EnumerateArray().Skip(lastUser+1).Where(m=>m.TryGetProperty("tool_calls",out _)).SelectMany(m=>m.GetProperty("tool_calls").EnumerateArray()).Select(c=>c.GetProperty("function").GetProperty("name").GetString()).LastOrDefault();
   if(step==0)return Call("search_customers",new{search="AGENT-C"});if(lastTool=="search_customers")return Call("search_products",new{search="AGENT-P"});
   var values=new Dictionary<string,object?>{["customerCode"]=Mode=="guessed"?"UNQUERIED-CUSTOMER":"AGENT-C",["date"]=BusinessDate.Today,["terms"]="秘密条款",["discountReason"]="整单优惠",["negotiatedGross"]=900.01m,["lines"]=new[]{new{productCode="AGENT-P",quantity=10,unitPrice=100,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}};
   if(Kind=="quotation")values["validUntil"]=BusinessDate.Today.AddDays(30);object args=values;
   if(Mode=="extra"){var dict=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(JsonSerializer.Serialize(args))!;dict["confirm"]=JsonSerializer.SerializeToElement(true);args=dict;}
   return Call("prepare_"+Kind,args);
  }
 }
 sealed class Handler:HttpMessageHandler
 {
  public string Body="",Mode="normal";protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken t){Body=await r.Content!.ReadAsStringAsync(t);if(Mode=="provider")return new(HttpStatusCode.InternalServerError){Content=new StringContent("PRIVATE_PROVIDER")};if(Mode=="bad")return new(HttpStatusCode.OK){Content=new StringContent("PRIVATE_PROVIDER")};var call=new{id="call1",type="function",function=new{name=Mode=="unknown"?"execute_sql":"usage_help",arguments="{}"}};return new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new{choices=new[]{new{finish_reason="tool_calls",message=new{tool_calls=Mode=="multiple"?new[]{call,call}:new[]{call}}}}}))};}
 }
}
