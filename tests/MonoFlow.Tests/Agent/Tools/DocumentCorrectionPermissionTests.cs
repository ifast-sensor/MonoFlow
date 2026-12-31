using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Document_correction_permissions_separate_write_scope_and_commit_revalidation_for_all_four_kinds()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var loan=await new LoanService(new FixedUser(f.User),f.Db).CreateAsync(new(){CustomerId=f.Customer,LoanDate=BusinessDate.Today,DueDate=BusinessDate.Today.AddDays(10),Reason="校验纠正权限",Lines=[new(){ProductId=f.Product,Quantity=1}]},Guid.NewGuid());
  foreach(var (kind,id) in new[]{("order",family.Order.Id),("contract",family.Contract.Id),("shipment",family.Shipment.Id),("loan",loan)}){
   var reads=new[]{"order","contract","shipment","loan"}.Select(k=>new Grant(k+".view",DataScope.All)).ToList();
   var person=await GroupUser(f,"correct-access-"+kind,reads.Append(new(kind+".write",DataScope.All)).ToList());var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="correct-access-"+kind);
   var service=new DocumentCorrectionService(new FixedUser(person.Id),f.Db);var admin=new DocumentCorrectionService(new FixedUser(f.User),f.Db);var original=await admin.GetAsync(kind,id);
   var input=new DocumentCorrectionInput{Kind=kind,Id=id,Version=original.Version,Date=original.Date.AddDays(-1),Reason="原件日期录错"};
   Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>service.GetAsync(kind,id))).Code);
   Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input))).Code);
   role.Grants=reads.Append(new Grant(DocumentCorrectionService.Permission(kind),DataScope.Owner)).ToList();await f.Workspace.SaveRoleAsync(role);role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);
   Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input))).Code);
   role.Grants=reads.Append(new Grant(DocumentCorrectionService.Permission(kind),DataScope.All)).ToList();await f.Workspace.SaveRoleAsync(role);role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);
   var preview=await service.PreviewAsync(input);Assert.DoesNotContain(role.Grants,g=>g.Permission==kind+".write");
   role.Grants=reads;await f.Workspace.SaveRoleAsync(role);role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);
   Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(input,preview,Guid.NewGuid()))).Code);Assert.Equal(original.Version,(await admin.GetAsync(kind,id)).Version);
   role.Grants=reads.Append(new Grant(DocumentCorrectionService.Permission(kind),DataScope.All)).ToList();await f.Workspace.SaveRoleAsync(role);role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);await service.SaveAsync(input,preview,Guid.NewGuid());Assert.Equal(input.Date,(await service.GetAsync(kind,id)).Date);
  }
 });
 [PostgreSqlFact]public Task Document_correction_permission_registration_does_not_grant_existing_roles()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await GroupUser(f,"ordinary-maintenance",new[]{"order","contract","shipment","loan"}.Select(k=>new Grant(k+".write",DataScope.All)).ToList());
  // Model an upgraded installation with no new correction grants, including its existing administrator roles.
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission LIKE '%.recording.correct'");await f.Db.MigrateAsync();
  Assert.Equal(4,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM permissions WHERE code LIKE '%.recording.correct'"));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM role_grants WHERE permission LIKE '%.recording.correct'"));
 });
 [PostgreSqlFact]public Task Document_correction_agent_accepts_correction_only_roles_for_all_four_update_tools()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var family=await CorrectionFamily(f);var loan=await new LoanService(new FixedUser(f.User),f.Db).CreateAsync(new(){CustomerId=f.Customer,LoanDate=BusinessDate.Today,DueDate=BusinessDate.Today.AddDays(10),Reason="借用",Lines=[new(){ProductId=f.Product,Quantity=1}]},Guid.NewGuid());
  foreach(var (kind,id,idField) in new[]{("order",family.Order.Id,"documentId"),("contract",family.Contract.Id,"contractId"),("shipment",family.Shipment.Id,"shipmentId"),("loan",loan,"loanId")}){
   var grants=new[]{"order","contract","shipment","loan"}.Select(k=>new Grant(k+".view",DataScope.All)).Append(new Grant(DocumentCorrectionService.Permission(kind),DataScope.All)).ToList();
   var person=await GroupUser(f,"correct-agent-"+kind,grants);var old=await new DocumentCorrectionService(new FixedUser(f.User),f.Db).GetAsync(kind,id);
   var args=new Dictionary<string,object>{{idField,id},{"correction",true},{"reason","日期录错"},{"changes",new{date=old.Date.AddDays(-1).ToString("yyyy-MM-dd")}}};
   var brain=new OperationSequenceBrain(("get_"+kind,new{id}),("prepare_"+kind+"_update",args));var agent=new AgentService(new FixedUser(person.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"按原件纠正日期");var detail=await agent.GetAsync(chat);
   Assert.True(detail.Proposals.Count==1,brain.Feedback+JsonSerializer.Serialize(detail));var proposal=Assert.Single(detail.Proposals);Assert.True(AgentService.RequiresAdjustmentConfirmation(proposal));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal(old.Date.AddDays(-1),(await new DocumentCorrectionService(new FixedUser(person.Id),f.Db).GetAsync(kind,id)).Date);
  }
 });
}
public sealed class DocumentCorrectionPermissionTests
{
 [Theory][InlineData("order")][InlineData("contract")][InlineData("shipment")][InlineData("loan")]
 public void Document_correction_catalog_and_confirmation_distinguish_update_modes(string kind)
 {
  Actor ActorFor(string permission)=>new(Guid.NewGuid(),Guid.NewGuid(),"授权测试",true,[new(kind+".view",DataScope.All),new(permission,DataScope.All)]);
  var corrector=ActorFor(DocumentCorrectionService.Permission(kind));var writer=ActorFor(kind+".write");var reader=ActorFor(kind+".view");var tool="prepare_"+kind+"_update";
  Assert.Contains(AgentService.AvailableTools(corrector),t=>t.Name==tool);Assert.DoesNotContain(AgentService.AvailableTools(reader),t=>t.Name==tool);
  if(kind=="loan")Assert.DoesNotContain(AgentService.AvailableTools(writer),t=>t.Name==tool);else Assert.Contains(AgentService.AvailableTools(writer),t=>t.Name==tool);
  var proposal=new AgentProposal{Kind=kind,Operation="update",PayloadJson=JsonSerializer.Serialize(new DocumentCorrectionInput{Kind=kind})};
  Assert.True(AgentService.CanPrepareProposal(corrector,proposal));Assert.False(AgentService.CanPrepareProposal(writer,proposal));
  proposal.PayloadJson="{}";Assert.False(AgentService.CanPrepareProposal(corrector,proposal));
  if(kind!="loan")Assert.True(AgentService.CanPrepareProposal(writer,proposal));
 }
}
