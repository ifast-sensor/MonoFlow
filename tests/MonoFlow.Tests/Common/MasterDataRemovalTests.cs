using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Master_data_removal_deletes_unused_records_and_preserves_referenced_values_snapshots_and_categories()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ws=f.Workspace;var product=await ws.ProductAsync(f.Product);var category=(await ws.CategoriesAsync()).Single(c=>c.Id==product.CategoryId);
  var empty=new Category{Name="可删除分类"};await ws.SaveCategoryAsync(empty);var unusedPlan=await ws.PreviewMasterDataRemovalAsync("category",new(empty.Id,1));Assert.Equal("delete",unusedPlan.Action);await ws.RemoveMasterDataAsync(unusedPlan);Assert.DoesNotContain(await ws.CategoriesAsync(),c=>c.Id==empty.Id);
  var definition=new ParameterDefinition{CategoryId=category.Id,Key="RANGE",Label="量程",Kind="Number",Unit="mm"};await ws.SaveParameterDefinitionAsync(definition);product=await ws.ProductAsync(f.Product);await ws.SaveParameterValuesAsync(product.Id,product.Version,[new(){DefinitionId=definition.Id,NumberValue=100}]);
  var sales=new SalesService(new FixedUser(f.User),f.Db);var quote=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};await sales.SaveQuoteAsync(quote,Guid.NewGuid());var before=(await sales.QuoteAsync(quote.Id)).Lines.Single().ParameterSnapshot;
  var paramPlan=await ws.PreviewMasterDataRemovalAsync("parameter",new(definition.Id,1));Assert.Equal("deactivate",paramPlan.Action);await ws.RemoveMasterDataAsync(paramPlan);Assert.False((await ws.ParameterDefinitionsAsync(category.Id)).Single(d=>d.Id==definition.Id).Active);Assert.Equal(100,(await ws.ParameterValuesAsync(f.Product)).Single().NumberValue);Assert.Equal(before,(await sales.QuoteAsync(quote.Id)).Lines.Single().ParameterSnapshot);
  var unused=new ParameterDefinition{CategoryId=category.Id,Key="UNUSED",Label="未引用参数",Kind="Text"};await ws.SaveParameterDefinitionAsync(unused);var plan=await ws.PreviewMasterDataRemovalAsync("parameter",new(unused.Id,1));Assert.Equal("delete",plan.Action);await ws.RemoveMasterDataAsync(plan);Assert.DoesNotContain(await ws.ParameterDefinitionsAsync(category.Id),d=>d.Id==unused.Id);
  var categoryPlan=await ws.PreviewMasterDataRemovalAsync("category",new(category.Id,category.Version));Assert.Equal("deactivate",categoryPlan.Action);await ws.RemoveMasterDataAsync(categoryPlan);Assert.False((await ws.CategoriesAsync()).Single(c=>c.Id==category.Id).Active);
  product=await ws.ProductAsync(f.Product);Assert.True(product.Active);product.Description="停用分类内仍可维护原型号";await ws.SaveProductAsync(product);Assert.Equal(product.Description,(await ws.ProductAsync(product.Id)).Description);
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveProductAsync(new(){Code="NEW-INACTIVE",Name="不能使用停用分类",CategoryId=category.Id}));
  var old=(await ws.ParameterDefinitionsAsync(category.Id)).Single(d=>d.Id==definition.Id);old.Label="历史参数仍可维护";await ws.SaveParameterDefinitionAsync(old);await Assert.ThrowsAsync<RuleViolation>(()=>ws.SaveParameterDefinitionAsync(new(){CategoryId=category.Id,Key="NEW",Label="不能新增"}));
 });
 [PostgreSqlFact]public Task Removal_rechecks_reference_plan_version_and_permissions_before_any_write()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ws=f.Workspace;var category=new Category{Name="预览后引用"};await ws.SaveCategoryAsync(category);var plan=await ws.PreviewMasterDataRemovalAsync("category",new(category.Id,1));await ws.SaveProductAsync(new(){Code="LATE-REF",Name="新引用",CategoryId=category.Id});await Assert.ThrowsAsync<RuleViolation>(()=>ws.RemoveMasterDataAsync(plan));Assert.True((await ws.CategoriesAsync()).Single(c=>c.Id==category.Id).Active);
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.PreviewMasterDataRemovalAsync("category",new(category.Id,999)));
  var role=new RoleInfo{Name="只维护产品",Grants=[new("product.view",DataScope.All),new("product.write",DataScope.All)]};await ws.SaveRoleAsync(role);var user=new UserEdit{Login="remove-no-grant",Name="未授权删除",Password="long-test-password",Roles=[role.Id]};await ws.SaveUserAsync(user);var limited=new WorkspaceService(new FixedUser(user.Id),f.Db);await Assert.ThrowsAsync<RuleViolation>(()=>limited.PreviewMasterDataRemovalAsync("category",new(category.Id,1)));Assert.True((await ws.CategoriesAsync()).Single(c=>c.Id==category.Id).Active);
 });
 [PostgreSqlFact]public Task Mixed_bulk_removal_deactivates_referenced_master_data_deletes_unused_and_keeps_business_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ws=f.Workspace;var product=await ws.ProductAsync(f.Product);var unused=new Product{Code="REMOVE-UNUSED",Name="未引用型号",CategoryId=product.CategoryId};await ws.SaveProductAsync(unused);
  var sales=new SalesService(new FixedUser(f.User),f.Db);var quote=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};await sales.SaveQuoteAsync(quote,Guid.NewGuid());var before=(await sales.QuoteAsync(quote.Id)).Lines.Single().ProductName;
  var items=new[]{new DeleteItem(product.Id,product.Version),new DeleteItem(unused.Id,1)};var plan=await ws.PreviewDeleteAsync("product",items);Assert.All(plan,p=>Assert.True(p.Allowed));Assert.Equal("deactivate",plan.Single(p=>p.Id==product.Id).Action);Assert.Equal("delete",plan.Single(p=>p.Id==unused.Id).Action);
  await ws.DeleteAsync("product",items,plan.ToDictionary(p=>p.Id,p=>p.Action));Assert.False((await ws.ProductAsync(product.Id)).Active);await Assert.ThrowsAsync<RuleViolation>(()=>ws.ProductAsync(unused.Id));Assert.Equal(before,(await sales.QuoteAsync(quote.Id)).Lines.Single().ProductName);
  var customer=await ws.CustomerAsync(f.Customer);await ws.DeleteAsync("customer",[new(customer.Id,customer.Version)]);Assert.False((await ws.CustomerAsync(customer.Id)).Active);Assert.NotNull(await sales.QuoteAsync(quote.Id));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='product.deactivate'"));
 });
 [PostgreSqlFact]public Task Bulk_auto_deactivation_requires_edit_scope_and_cannot_change_the_confirmed_plan()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ws=f.Workspace;var product=await ws.ProductAsync(f.Product);var before=await ws.PreviewDeleteAsync("product",[new(product.Id,product.Version)]);
  var sales=new SalesService(new FixedUser(f.User),f.Db);await sales.SaveQuoteAsync(new(){CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]},Guid.NewGuid());await Assert.ThrowsAsync<RuleViolation>(()=>ws.DeleteAsync("product",[new(product.Id,product.Version)],before.ToDictionary(p=>p.Id,p=>p.Action)));Assert.True((await ws.ProductAsync(product.Id)).Active);
  var role=new RoleInfo{Name="可删除但不可编辑",Grants=[new("product.view",DataScope.All),new("product.delete",DataScope.All)]};await ws.SaveRoleAsync(role);var user=new UserEdit{Login="delete-without-edit",Name="只可删无引用",Password="long-test-password",Roles=[role.Id]};await ws.SaveUserAsync(user);var limited=new WorkspaceService(new FixedUser(user.Id),f.Db);Assert.False(Assert.Single(await limited.PreviewDeleteAsync("product",[new(product.Id,product.Version)])).Allowed);await Assert.ThrowsAsync<RuleViolation>(()=>limited.DeleteAsync("product",[new(product.Id,product.Version)]));Assert.True((await ws.ProductAsync(product.Id)).Active);
 });
}
