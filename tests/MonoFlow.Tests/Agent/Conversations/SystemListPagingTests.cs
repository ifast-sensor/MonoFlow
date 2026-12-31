using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task User_list_pages_keep_roles_and_require_administration()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var role=new RoleInfo{Name="列表角色",Grants=[new("customer.view",DataScope.Owner)]};
  await f.Workspace.SaveRoleAsync(role);
  for(var i=0;i<3;i++)await f.Workspace.SaveUserAsync(new(){Login="page-"+i,Name="分页人员 "+i,Password="long-test-password",Roles=[role.Id]});
  var first=await f.Workspace.UsersPageAsync(new(){Search="page-",PageSize=2});
  var second=await f.Workspace.UsersPageAsync(new(){Search="page-",Page=2,PageSize=2});
  Assert.Equal(3,first.Total);Assert.Equal(2,first.Items.Count);Assert.Single(second.Items);
  Assert.Empty(first.Items.Select(u=>u.Id).Intersect(second.Items.Select(u=>u.Id)));
  Assert.All(first.Items.Concat(second.Items),u=>Assert.Equal(role.Id,Assert.Single(u.Roles)));
  var all=await f.Workspace.UsersAsync();
  Assert.Equal(all.Single(u=>u.Id==first.Items[0].Id).Roles,first.Items[0].Roles);
  var restored=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);
  Assert.Equal("customer.view",Assert.Single(restored.Grants).Permission);
  var restricted=new WorkspaceService(new FixedUser(first.Items[0].Id),f.Db);
  await Assert.ThrowsAsync<RuleViolation>(()=>restricted.UsersPageAsync(new()));
  await f.Workspace.DeleteUserAsync(second.Items[0].Id,second.Items[0].Version);
  var clamped=await f.Workspace.UsersPageAsync(new(){Search="page-",Page=2,PageSize=2});
  Assert.Equal(1,clamped.Page);Assert.Equal(2,clamped.Total);
 });
 sealed class ListTemplateAnalyzer:ITemplateAnalyzer
 {
  public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot snapshot,CancellationToken token)=>Task.FromResult(new TemplateAnalysisResult(null));
 }
 [PostgreSqlFact]public Task Template_list_and_schedule_options_are_paged_without_details_or_cross_user_data()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var current=new FixedUser(f.User);
  var templates=new TemplateService(current,f.Db,new OfficeTemplateInspector(),new ListTemplateAnalyzer());
  var bytes=TemplateIntakeTests.Sample("quotation","docx");
  for(var i=0;i<3;i++)await templates.UploadAsync(new(Guid.NewGuid(),0,Guid.NewGuid(),"quotation","分页模板 "+i),"quote.docx",new MemoryStream(bytes));
  var page=await templates.PageAsync("quotation",new(){PageSize=2});
  Assert.Equal(3,page.Total);Assert.Equal(2,page.Items.Count);
  Assert.Empty((await templates.PageAsync("shipment",new())).Items);
  Assert.All(page.Items,t=>Assert.True(string.IsNullOrEmpty(t.MappingJson)));
  var next=await templates.PageAsync("quotation",new(){Page=2,PageSize=2});
  Assert.Single(next.Items);Assert.Empty(page.Items.Select(t=>t.Id).Intersect(next.Items.Select(t=>t.Id)));
  var schedules=new AgentScheduledTaskService(current,f.Db);
  for(var i=0;i<3;i++)await SaveAutomation(schedules,new(){Name="分页任务 "+i,Prompt="仅查询资料",Schedule=new(){StartDate=DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1)}});
  var options=await schedules.OptionsAsync(new(){Search="分页任务",PageSize=2});
  Assert.Equal(3,options.Total);Assert.Equal(2,options.Items.Count);
  Assert.Single((await schedules.OptionsAsync(new(){Search="分页任务",Page=2,PageSize=2})).Items);
  var peer=await GroupUser(f,"option-reader");
  Assert.Empty((await new AgentScheduledTaskService(new FixedUser(peer.Id),f.Db).OptionsAsync(new())).Items);
 });
}
