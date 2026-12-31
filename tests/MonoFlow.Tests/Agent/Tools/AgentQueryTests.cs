using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<(Guid Quote,Guid Order,Guid Contract,Guid Shipment)> QueryDocumentsFixture(Fixture f)
 {
  var sales=new SalesService(new FixedUser(f.User),f.Db);var contracts=new ContractService(new FixedUser(f.User),f.Db);var shipments=new ShipmentService(new FixedUser(f.User),f.Db);
  List<QuoteLineInput> Lines()=>[new(){ProductId=f.Product,Quantity=10,UnitPrice=100,TaxRate=13,DeliveryDate=BusinessDate.Today}];
  var quote=await sales.SaveQuoteAsync(new(){CustomerId=f.Customer,Terms="商务秘密条款",Lines=Lines()},Guid.NewGuid());
  var order=await sales.SaveDirectOrderAsync(new(){CustomerId=f.Customer,Terms="商务秘密条款",Lines=Lines()},Guid.NewGuid());var o=await sales.OrderAsync(order);await sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid()));o=await sales.OrderAsync(order);
  var contract=await contracts.SaveAsync(new(){OrderId=order,Title="查询验收合同",Terms="合同秘密条款",Payments=[new(){Label="尾款",Amount=o.Gross!.Value}]},Guid.NewGuid());
  var shipment=await shipments.SaveAsync(new(){OrderId=order,Recipient=o.Recipient,Phone=o.Phone,Address=o.ShippingAddress,Lines=[new(){OrderItemId=o.Lines[0].Id,Quantity=4}]},Guid.NewGuid());return(quote,order,contract,shipment);
 }
 static async Task<Guid> Query(AgentService service,QueryBrain model,string kind,bool detail=true)
 {model.Kind=kind;model.Detail=detail;model.Results.Clear();var id=await service.CreateAsync();await service.SendAsync(id,Guid.NewGuid(),"查询业务进度");return id;}
 [PostgreSqlFact]
 public Task Document_queries_reuse_current_business_snapshots_and_never_change_documents()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);var model=new QueryBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));
  foreach(var kind in new[]{"quotation","order","contract","shipment"}){var id=await Query(agent,model,kind);var view=await agent.GetAsync(id);Assert.Empty(view.Proposals);Assert.Single(view.Documents);Assert.Equal("ready",view.Turns.Single().State);Assert.Equal(2,model.Results.Count);}
  var draft=JsonDocument.Parse(model.Results.Last()).RootElement.GetProperty("detail");Assert.Equal(0,draft.GetProperty("lines")[0].GetProperty("effectiveShippedQuantity").GetDecimal());Assert.DoesNotContain("unitPrice",model.Results.Last());
  var shipments=new ShipmentService(new FixedUser(f.User),f.Db);var sh=await shipments.GetAsync(ids.Shipment);await shipments.ActAsync(new(sh.Id,sh.Version,Guid.NewGuid(),BusinessDate.Today),"post");sh=await shipments.GetAsync(ids.Shipment);await shipments.CorrectAsync(new(sh.Id,sh.Version,Guid.NewGuid(),"误确认1台",true,new(){{sh.Lines[0].Id,1}}));
  await Query(agent,model,"order");var line=JsonDocument.Parse(model.Results.Last()).RootElement.GetProperty("detail").GetProperty("lines")[0];Assert.Equal(10,line.GetProperty("quantity").GetDecimal());Assert.Equal(3,line.GetProperty("shippedQuantity").GetDecimal());Assert.Equal(7,line.GetProperty("remainingQuantity").GetDecimal());Assert.Equal(100,line.GetProperty("unitPrice").GetDecimal());
  await Query(agent,model,"shipment");Assert.Equal(3,JsonDocument.Parse(model.Results.Last()).RootElement.GetProperty("detail").GetProperty("lines")[0].GetProperty("effectiveShippedQuantity").GetDecimal());
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM shipments"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_proposals"));
 });
 [PostgreSqlFact]
 public Task Warehouse_queries_hide_money_and_revoking_delivery_access_locks_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);var role=new RoleInfo{Name="仓库查询",Grants=[new("order.view",DataScope.Delivery),new("shipment.view",DataScope.Delivery)]};await f.Workspace.SaveRoleAsync(role);var user=new UserEdit{Login="warehouse-query",Name="仓库",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);
  await f.Sql.ExecuteAsync("INSERT INTO order_delivery_users SELECT company_id,id,@user FROM orders WHERE id=@id",new{user=user.Id,id=ids.Order});var model=new QueryBrain();var agent=new AgentService(new FixedUser(user.Id),f.Db,new ProposalRequestModel(model));
  var chat=await Query(agent,model,"order");Assert.Contains("get_order",model.LastTools);Assert.DoesNotContain("get_contract",model.LastTools);Assert.DoesNotContain("prepare_order",model.LastTools);Assert.DoesNotContain("unitPrice",model.Results.Last());Assert.DoesNotContain("商务秘密",model.Results.Last());Assert.DoesNotContain("\"total\":1130",model.Results.Last());Assert.False((await agent.GetAsync(chat)).Documents.Single().Amounts);
  await Query(agent,model,"shipment");Assert.DoesNotContain("unitPrice",string.Join("",model.Results));Assert.DoesNotContain("terms",string.Join("",model.Results));
  await f.Sql.ExecuteAsync("DELETE FROM order_delivery_users WHERE user_id=@Id",user);Assert.All((await agent.GetAsync(chat)).Turns,t=>{Assert.True(t.ContentRestricted);Assert.Empty(t.Answer);});Assert.Empty((await agent.GetAsync(chat)).Events);await Query(agent,model,"order",false);Assert.Equal(0,JsonDocument.Parse(model.Results.Single()).RootElement.GetProperty("total").GetInt32());
 });
 [PostgreSqlFact]
 public Task Amount_scope_is_independent_and_business_membership_changes_revoke_old_answers()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);var role=new RoleInfo{Name="查询业务",Grants=[new("quotation.view",DataScope.All),new("quotation.amount.read",DataScope.Business),new("order.view",DataScope.All),new("order.amount.read",DataScope.Business),new("contract.view",DataScope.All),new("contract.amount.read",DataScope.Business)]};await f.Workspace.SaveRoleAsync(role);var user=new UserEdit{Login="business-query",Name="业务",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);var model=new QueryBrain();var agent=new AgentService(new FixedUser(user.Id),f.Db,new ProposalRequestModel(model));
  foreach(var (kind,id) in new[]{("quotation",ids.Quote),("order",ids.Order),("contract",ids.Contract)})
  {
   await Query(agent,model,kind);Assert.DoesNotContain("unitPrice",model.Results.Last());Assert.DoesNotContain("terms",model.Results.Last());Assert.DoesNotContain("payments",model.Results.Last());
   await f.Sql.ExecuteAsync($"INSERT INTO document_participants(company_id,{kind}_id,user_id) SELECT company_id,@id,@user FROM users WHERE id=@user",new{kind,id,user=user.Id});
   var chat=await Query(agent,model,kind);Assert.True((await agent.GetAsync(chat)).Documents.Single().Amounts);Assert.Contains("unitPrice",model.Results.Last());
   await f.Sql.ExecuteAsync("DELETE FROM document_participants WHERE kind=@kind AND document_id=@id AND user_id=@user",new{kind,id,user=user.Id});Assert.All((await agent.GetAsync(chat)).Turns,t=>{Assert.True(t.ContentRestricted);Assert.Empty(t.Answer);});Assert.Empty((await agent.GetAsync(chat)).Events);
  }
 });
 [PostgreSqlFact]
 public Task Query_protocol_bounds_and_cross_company_ids_are_rejected()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await QueryDocumentsFixture(f);var model=new QueryBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));
  foreach(var bad in new[]{"page","extra","guessed"}){model.Bad=bad;var id=await Query(agent,model,"order");AssertRejectedTurn(await agent.GetAsync(id),model.Rejection);}
  model.Bad="";var company=Guid.NewGuid();var user=Guid.NewGuid();var role=Guid.NewGuid();await f.Sql.ExecuteAsync("INSERT INTO companies VALUES(@company,'其他');INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@user,@company,'other-query','其他','unused');INSERT INTO roles(id,company_id,name) VALUES(@role,@company,'查询');INSERT INTO role_grants VALUES(@company,@role,'order.view','All'),(@company,@role,'system.model','All');INSERT INTO user_roles VALUES(@company,@user,@role)",new{company,user,role});
  var endpoints=new ModelEndpointService(new FixedUser(user),f.Db,new Secrets(),new Probe());var endpoint=new ModelEndpointEdit{Name="其他模型",BaseUrl="https://model.example/v1",Model="test",ApiKey="private",Tools=true};await endpoints.SaveAsync(endpoint);var e=await endpoints.GetAsync(endpoint.Id);await endpoints.TestAsync(e.Id,e.Version);await endpoints.ActivateAsync(e.Id,e.Version,null);
  var other=new AgentService(new FixedUser(user),f.Db,new ProposalRequestModel(model));await Query(other,model,"order",false);Assert.Equal(0,JsonDocument.Parse(model.Results.Single()).RootElement.GetProperty("total").GetInt32());
  var chat=await Query(agent,model,"order");await Assert.ThrowsAsync<RuleViolation>(()=>other.GetAsync(chat));
 });
 [PostgreSqlFact]
 public Task Permission_changed_while_model_reads_result_prevents_answer_publication()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await QueryDocumentsFixture(f);var model=new QueryBrain{During=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.amount.read'")};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查询订单");Assert.Equal("failed",(await agent.GetAsync(chat)).Turns.Single().State);Assert.All((await agent.GetAsync(chat)).Turns,t=>{Assert.True(t.ContentRestricted);Assert.Empty(t.Answer);});Assert.Empty((await agent.GetAsync(chat)).Events);Assert.Equal("",await f.Sql.ExecuteScalarAsync<string>("SELECT answer FROM agent_turns WHERE conversation_id=@chat",new{chat}));
 });
 [PostgreSqlFact]
 public Task Search_pagination_is_bounded_and_literal_wildcards_do_not_expand_scope()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var sales=new SalesService(new FixedUser(f.User),f.Db);for(var i=0;i<11;i++)await sales.SaveDirectOrderAsync(new(){CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,TaxRate=13}]},Guid.NewGuid());
  var model=new QueryBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));await Query(agent,model,"order",false);var first=JsonDocument.Parse(model.Results.Single()).RootElement;Assert.Equal(11,first.GetProperty("total").GetInt32());Assert.Equal(10,first.GetProperty("items").GetArrayLength());var seen=first.GetProperty("items").EnumerateArray().Select(x=>x.GetProperty("id").GetGuid()).ToHashSet();
  model.Page=2;await Query(agent,model,"order",false);var last=JsonDocument.Parse(model.Results.Single()).RootElement;Assert.Single(last.GetProperty("items").EnumerateArray());Assert.DoesNotContain(last.GetProperty("items")[0].GetProperty("id").GetGuid(),seen);
  model.Page=1;model.Search="%_";await Query(agent,model,"order",false);Assert.Equal(0,JsonDocument.Parse(model.Results.Single()).RootElement.GetProperty("total").GetInt32());
 });
 sealed class QueryBrain:IAgentModel
 {
  public string? Rejection;public string Kind="order",Bad="",Search="";public int Page=1;public bool Detail=true;public List<string> Results=[];public string[] LastTools=[];public Func<Task>? During;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Rejection=RejectedReceiptStatus(messages);if(Rejection is not null)return new("查询被拒绝，请核对参数或访问范围。");
   LastTools=tools.Select(t=>t.Name).ToArray();var ms=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(ms,m=>m.GetProperty("role").GetString()=="user");var results=ms.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();Results=results.Select(m=>m.GetProperty("content").GetString()!).ToList();
   AgentModelReply Call(string name,object args)=>new("",new("query-"+results.Length,name,JsonSerializer.Serialize(args)));
   if(results.Length==0||Bad=="extra")return Bad=="extra"?Call("search_"+Kind+"s",new{search="",page=1,sql="not allowed"}):Call("search_"+Kind+"s",new{search=Search,page=Bad=="page"?0:Page});
   if(During is not null)await During();
   if((results.Length==1||Bad=="guessed")&&Detail){var id=JsonDocument.Parse(Results[0]).RootElement.GetProperty("items")[0].GetProperty("id").GetGuid();return Call("get_"+Kind,new{id=Bad=="guessed"?Guid.NewGuid():id});}
   return new("已按当前权限查询，请打开单据核对最新状态。");
  }
 }
}
