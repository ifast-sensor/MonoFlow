using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed class BusinessCollaborationTests
{
 [PostgreSqlFact]public async Task Document_sharing_tasks_and_handoffs_enforce_independent_scopes_and_immediate_revocation()
 {
  var name="monoflow_test_"+Guid.NewGuid().ToString("N");await using var root=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"));await root.OpenAsync();await root.ExecuteAsync($"CREATE DATABASE {name}");var cs=new NpgsqlConnectionStringBuilder(root.ConnectionString){Database=name,Pooling=false}.ConnectionString;
  try{
   await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var ws=new WorkspaceService(new FixedUser(id),db);var sales=new SalesService(new FixedUser(id),db);var contracts=new ContractService(new FixedUser(id),db);var collab=new CollaborationService(new FixedUser(id),db);
   var role=new RoleInfo{Name="验收全权",Grants=PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await ws.SaveRoleAsync(role);var admin=(await ws.UsersAsync()).Single();await ws.SaveUserAsync(new(){Id=id,Login=admin.Login,Name=admin.Name,Version=admin.Version,Roles=admin.Roles.Append(role.Id).ToArray()});
   async Task<UserEdit> User(string login,List<Grant> grants){var r=new RoleInfo{Name=login,Grants=grants};await ws.SaveRoleAsync(r);var u=new UserEdit{Login=login,Name=login,Password="long-test-password",Roles=[r.Id]};await ws.SaveUserAsync(u);return u;}
   var business=await User("business",[new("quotation.view",DataScope.Business),new("quotation.amount.read",DataScope.Owner),new("order.view",DataScope.Business),new("order.amount.read",DataScope.Business),new("contract.view",DataScope.Business),new("contract.amount.read",DataScope.Business),new("workitem.complete",DataScope.Business)]);
   var bare=await User("bare",[]);var owner=await User("owner",[new("order.view",DataScope.Owner),new("order.amount.read",DataScope.Owner),new("workitem.complete",DataScope.Owner)]);
   var memberSales=new SalesService(new FixedUser(business.Id),db);var memberContracts=new ContractService(new FixedUser(business.Id),db);var memberCollab=new CollaborationService(new FixedUser(business.Id),db);
   var cat=new Category{Name="仪器"};await ws.SaveCategoryAsync(cat);var product=new Product{Code="P1",Name="测试仪",CategoryId=cat.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=100}]);var customer=new Customer{Code="C1",Name="协作客户",Addresses=[new(){Label="收货",Recipient="王工",Line="上海路 1 号",DefaultShipping=true}]};await ws.SaveCustomerAsync(customer);
   var quote=new QuoteDraft{CustomerId=customer.Id,Lines=[new(){ProductId=product.Id,Quantity=1,UnitPrice=100}]};await sales.SaveQuoteAsync(quote,Guid.NewGuid());
   var draft=new OrderDraft{CustomerId=customer.Id,Lines=[new(){ProductId=product.Id,Quantity=1,UnitPrice=100,DeliveryDate=BusinessDate.Today}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
   var cd=new ContractDraft{OrderId=order.Id,Title="协作合同",Terms="商业条款",Payments=[new(){Label="全款",Amount=100}]};await contracts.SaveAsync(cd,Guid.NewGuid());
   async Task Share(BusinessTarget target,Guid[] members,Guid? newOwner=null){var current=await collab.GetAsync(target);await collab.ShareAsync(new(target,current.Document.Version,Guid.NewGuid(),newOwner??current.Document.Access.OwnerId,members,"协作说明含金额 999999"));}
   var qt=new BusinessTarget("quotation",quote.Id);var ot=new BusinessTarget("order",order.Id);var ct=new BusinessTarget("contract",cd.Id);
   Assert.Empty((await memberSales.PageAsync(new(),true)).Items);await Share(qt,[business.Id,bare.Id]);
   Assert.Empty((await memberCollab.GetAsync(qt)).History);Assert.Null((await memberSales.QuoteAsync(quote.Id)).Gross);Assert.Null((await memberSales.PageAsync(new())).Items.Single().Gross);await Assert.ThrowsAsync<RuleViolation>(()=>new SalesService(new FixedUser(bare.Id),db).QuoteAsync(quote.Id));
   await Share(ot,[business.Id]);Assert.Contains((await memberCollab.GetAsync(ot)).History,x=>x.Reason.Contains("999999"));Assert.Equal(100,(await memberSales.OrderAsync(order.Id)).Gross);Assert.Equal(100,(await memberSales.PageAsync(new(),true)).Items.Single().Gross);
   await Assert.ThrowsAsync<RuleViolation>(()=>memberContracts.GetAsync(cd.Id));await Share(ct,[business.Id]);Assert.Equal(100,(await memberContracts.GetAsync(cd.Id)).Amount);Assert.Equal(100,(await memberContracts.PageAsync(new())).Items.Single().Amount);
   var current=await collab.GetAsync(ot);await Assert.ThrowsAsync<RuleViolation>(()=>memberCollab.ShareAsync(new(ot,current.Document.Version,Guid.NewGuid(),business.Id,[],"不能自行移交")));
   await Assert.ThrowsAsync<RuleViolation>(()=>collab.ShareAsync(new(ot,current.Document.Version-1,Guid.NewGuid(),id,[],"过期版本")));
   await Assert.ThrowsAsync<RuleViolation>(()=>collab.ShareAsync(new(ot,current.Document.Version,Guid.NewGuid(),id,[id],"负责人重复")));
   var foreignCompany=Guid.NewGuid();var foreign=Guid.NewGuid();await sql.ExecuteAsync("INSERT INTO companies VALUES(@foreignCompany,'other'); INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@foreign,@foreignCompany,'foreign','外部','unused')",new{foreignCompany,foreign});await Assert.ThrowsAsync<RuleViolation>(()=>collab.ShareAsync(new(ot,current.Document.Version,Guid.NewGuid(),id,[foreign],"跨公司")));
   await Assert.ThrowsAsync<RuleViolation>(()=>collab.CreateAsync(new(ot,current.Document.Version,Guid.NewGuid(),bare.Id,"无阅读权限",null)));
   var quoteVersion=(await collab.GetAsync(qt)).Document.Version;await Assert.ThrowsAsync<RuleViolation>(()=>collab.CreateAsync(new(qt,quoteVersion,Guid.NewGuid(),business.Id,"无金额权限",null)));
   var create=new WorkItemCreate(ot,current.Document.Version,Guid.NewGuid(),business.Id,"核对尾款 999999",BusinessDate.Today.AddDays(-1));var task=await collab.CreateAsync(create);Assert.Equal(task,await collab.CreateAsync(create));await Assert.ThrowsAsync<RuleViolation>(()=>collab.CreateAsync(create with{Title="重复标识换内容"}));
   Assert.Equal(1,(await memberCollab.TasksAsync(new())).Total);Assert.Equal(0,(await new CollaborationService(new FixedUser(bare.Id),db).TasksAsync(new())).Total);Assert.Contains(await sales.OrderEndBlockersAsync(order.Id,"close"),x=>x.Contains("商务待办"));
   var t=(await memberCollab.TasksAsync(new())).Items.Single();await Assert.ThrowsAsync<RuleViolation>(()=>collab.ActAsync(new(t.Id,t.Version,Guid.NewGuid(),"complete","他人不能代办")));await Assert.ThrowsAsync<RuleViolation>(()=>memberCollab.ActAsync(new(t.Id,t.Version,Guid.NewGuid(),"cancel","无管理权限")));await Assert.ThrowsAsync<RuleViolation>(()=>memberCollab.ActAsync(new(t.Id,t.Version,Guid.NewGuid(),"complete"," ")));
   await Share(ot,[]);Assert.Equal(0,(await memberSales.PageAsync(new(),true)).Total);Assert.Equal(0,(await memberCollab.TasksAsync(new())).Total);await Assert.ThrowsAsync<RuleViolation>(()=>memberCollab.ActAsync(new(t.Id,t.Version,Guid.NewGuid(),"complete","撤权后不能办理")));
   // Re-sharing recovers the pending task; no implicit completion or deletion on revocation.
   await Share(ot,[business.Id]);var done=new WorkItemAction(t.Id,t.Version,Guid.NewGuid(),"complete","已核对 999999");await memberCollab.ActAsync(done);await memberCollab.ActAsync(done);Assert.Equal(0,(await memberCollab.TasksAsync(new())).Total);Assert.Equal("已核对 999999",(await memberCollab.TasksAsync(new(),status:"completed")).Items.Single().Result);
   await Assert.ThrowsAsync<RuleViolation>(()=>memberCollab.ActAsync(done with{Key=Guid.NewGuid()}));Assert.DoesNotContain(await sales.OrderEndBlockersAsync(order.Id,"close"),x=>x.Contains("商务待办"));
   // Contract tasks also block the order even when the order operator cannot read that contract.
   var ctask=await collab.CreateAsync(new(ct,(await collab.GetAsync(ct)).Document.Version,Guid.NewGuid(),business.Id,"整理合同",null));Assert.Contains(await sales.OrderEndBlockersAsync(order.Id,"cancel"),x=>x.Contains("商务待办"));var cancel=new WorkItemAction(ctask,1,Guid.NewGuid(),"cancel","交接取消 999999");await collab.ActAsync(cancel);await collab.ActAsync(cancel);
   // Owner handoff keeps creator and does not transfer downstream contract relations or delivery duties.
   await Share(ot,[],owner.Id);Assert.Equal(owner.Id,(await sales.OrderAsync(order.Id)).OwnerId);Assert.Equal(id,await sql.ExecuteScalarAsync<Guid>("SELECT created_by FROM orders WHERE id=@Id",order));Assert.Empty((await sales.OrderAsync(order.Id)).DeliveryUsers);Assert.Equal(id,(await contracts.GetAsync(cd.Id)).OwnerId);Assert.Equal(0,(await memberSales.PageAsync(new(),true)).Total);Assert.Equal(100,(await new SalesService(new FixedUser(owner.Id),db).OrderAsync(order.Id)).Gross);
   Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE details LIKE '%999999%'"));
   // A member can see a record through Business while money still requires a separate grant scope.
   var memberRole=(await ws.RolesAsync()).Single(x=>x.Id==business.Roles.Single());memberRole.Grants.RemoveAll(x=>x.Permission=="contract.amount.read");memberRole.Grants.Add(new("contract.amount.read",DataScope.Owner));await ws.SaveRoleAsync(memberRole);Assert.Null((await memberContracts.GetAsync(cd.Id)).Amount);Assert.Null((await memberContracts.PageAsync(new())).Items.Single().Amount);Assert.Equal(0,(await memberCollab.TasksAsync(new(),status:"all")).Total);
   // Creating a task and cancelling an order must not leave open work attached to an ended order.
   var raceDraft=new OrderDraft{CustomerId=customer.Id,Lines=[new(){ProductId=product.Id,Quantity=1,UnitPrice=100}]};await sales.SaveDirectOrderAsync(raceDraft,Guid.NewGuid());var raceOrder=await sales.OrderAsync(raceDraft.Id);var raceTarget=new BusinessTarget("order",raceOrder.Id);
   var outcomes=await Task.WhenAll(new Func<Task>[] {async()=>{await collab.CreateAsync(new(raceTarget,raceOrder.Version,Guid.NewGuid(),id,"待核对",null));},async()=>{await sales.EndOrderAsync(new(raceOrder.Id,raceOrder.Version,Guid.NewGuid(),"停止办理"),"cancel");}}.Select(async work=>{try{await work();return true;}catch(RuleViolation){return false;}}));Assert.Single(outcomes,x=>x);
   Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM work_items w JOIN orders o ON o.company_id=w.company_id AND o.id=w.order_id WHERE o.status IN ('closed','cancelled') AND w.status='open'"));
   await Assert.ThrowsAsync<RuleViolation>(()=>collab.GetAsync(new("users",id)));
  }finally{NpgsqlConnection.ClearAllPools();if(!TestDatabaseRetention.Enabled)await root.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");}
 }
}
