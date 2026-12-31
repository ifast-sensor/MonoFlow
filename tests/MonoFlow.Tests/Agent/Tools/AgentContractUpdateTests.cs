using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<(Contract Contract,Guid User,AgentService Agent,ContractUpdateBrain Model)> ContractUpdateSetup(Fixture f)
 {
  var source=await ContractSetup(f);var contracts=new ContractService(new FixedUser(source.User),f.Db);
  var id=await contracts.SaveAsync(new(){OrderId=source.Order.Id,Title="原合同标题",ExternalNumber="C-OLD",Terms="原交付条款",EffectiveFrom=BusinessDate.Today,EffectiveTo=BusinessDate.Today.AddDays(60),Payments=[new(){Label="预付款",Amount=300},new(){Label="尾款",Trigger="验收后",Amount=700}]},Guid.NewGuid());
  var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="contract-agent");role.Grants.RemoveAll(g=>g.Permission.StartsWith("order."));await f.Workspace.SaveRoleAsync(role);
  var saved=await contracts.GetAsync(id);var model=new ContractUpdateBrain(saved);return(saved,source.User,new(new FixedUser(source.User),f.Db,new ProposalRequestModel(model)),model);
 }
 static ContractDraft EditContract(Contract c,string terms)=>new(){Id=c.Id,OrderId=c.OrderId!.Value,Version=c.Version,Date=c.Date,Title=c.Title,ExternalNumber=c.ExternalNumber,EffectiveFrom=c.EffectiveFrom,EffectiveTo=c.EffectiveTo,Terms=terms,Payments=c.Payments};
 [PostgreSqlFact]public Task Contract_update_prepares_diff_without_writing_and_confirmation_updates_once()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"修改正文为新交付条款");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);Assert.Equal("update",p.Operation);var preview=JsonSerializer.Deserialize<AgentContractUpdatePreview>(p.PreviewJson)!;
  Assert.Equal("原交付条款",preview.Before.Terms);Assert.Equal("新交付条款",preview.After.Terms);Assert.Equal(s.Contract.Version,preview.Version);Assert.Equal(preview.Before.Title,preview.After.Title);Assert.Equal(s.Contract.Amount,preview.Amount);var service=new ContractService(new FixedUser(s.User),f.Db);Assert.Equal("原交付条款",(await service.GetAsync(s.Contract.Id)).Terms);
  Assert.Contains("prepare_contract_update",s.Model.Tools);Assert.DoesNotContain("prepare_contract",s.Model.Tools);Assert.DoesNotContain("get_order",s.Model.Tools);
  await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,"bad"));var results=await Task.WhenAll(s.Agent.ConfirmAsync(c,p.Id,p.Hash),s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.All(results,id=>Assert.Equal(s.Contract.Id,id));var saved=await service.GetAsync(s.Contract.Id);
  Assert.Equal(s.Contract.Version+1,saved.Version);Assert.Equal(s.Contract.VersionId,saved.VersionId);Assert.Equal(s.Contract.Number,saved.Number);Assert.Equal(s.Contract.OwnerId,saved.OwnerId);Assert.Equal(s.Contract.Revision,saved.Revision);Assert.Equal("draft",saved.Status);Assert.Equal("新交付条款",saved.Terms);Assert.Equal(JsonSerializer.Serialize(s.Contract.Payments),JsonSerializer.Serialize(saved.Payments));Assert.Equal(JsonSerializer.Serialize(s.Contract.Lines),JsonSerializer.Serialize(saved.Lines));Assert.Equal(s.Contract.Amount,saved.Amount);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contract_versions"));Assert.Null(saved.SignedDate);
  Assert.All(await f.Workspace.AuditAsync(),e=>{Assert.DoesNotContain("新交付条款",e.Details);Assert.DoesNotContain("原交付条款",e.Details);});
 });
 [PostgreSqlFact]public Task Contract_update_clear_fields_and_replace_payments_preserves_unspecified_values()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);s.Model.Changes=new{externalNumber="",effectiveTo=(DateOnly?)null,payments=new[]{new{label="一次付清",trigger="约定日期",dueDate=BusinessDate.Today.AddDays(10),amount=1000}}};var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"清空外部编号及结束日期，改为约定日期一次付清");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);await s.Agent.ConfirmAsync(c,p.Id,p.Hash);var saved=await new ContractService(new FixedUser(s.User),f.Db).GetAsync(s.Contract.Id);Assert.Equal("",saved.ExternalNumber);Assert.Null(saved.EffectiveTo);Assert.Equal(s.Contract.EffectiveFrom,saved.EffectiveFrom);Assert.Equal(s.Contract.Terms,saved.Terms);Assert.Equal(s.Contract.Title,saved.Title);Assert.Equal(1000,Assert.Single(saved.Payments).Amount);
 });
 [PostgreSqlFact]public Task Contract_update_rejects_unread_ids_stale_versions_immutable_fields_noops_and_invalid_payments()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);
  foreach(var mode in new[]{"unread","guessed","caller-version","duplicate"}){s.Model.Mode=mode;var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),mode);var view=await s.Agent.GetAsync(c);AssertRejectedTurn(view,s.Model.Rejection);}
  s.Model.Mode="normal";
  object[] invalid=[new{amount=900},new{orderId=Guid.NewGuid()},new{date=BusinessDate.Today},new{ownerId=f.User},new{status="approved"},new{title=""},new{terms=(string?)null},new{},new{terms="原交付条款"},new{effectiveTo=BusinessDate.Today.AddDays(-1)},new{payments=new[]{new{label="不平衡",trigger="签署后",dueDate=(DateOnly?)null,amount=999}}},new{payments=new[]{new{label="无日期",trigger="约定日期",dueDate=(DateOnly?)null,amount=1000}}},new{payments=new[]{new{label="负数",trigger="签署后",dueDate=(DateOnly?)null,amount=-1000}}},new{payments=new[]{new{label="非法精度",trigger="签署后",dueDate=(DateOnly?)null,amount=999.999m}}}];
  foreach(var changes in invalid){s.Model.Changes=changes;var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"无效修改");var view=await s.Agent.GetAsync(c);Assert.Empty(view.Proposals);var input=JsonSerializer.SerializeToElement(changes);var unknown=input.TryGetProperty("terms",out var value)&&value.ValueKind==JsonValueKind.Null;AssertRejectedTurn(view,s.Model.Rejection);if(unknown)Assert.Contains("未明确",view.Turns.Single().Answer);}
  var saved=await new ContractService(new FixedUser(s.User),f.Db).GetAsync(s.Contract.Id);Assert.Equal(s.Contract.Version,saved.Version);Assert.Equal(s.Contract.Terms,saved.Terms);
 });
 [PostgreSqlFact]public Task Contract_update_does_not_overwrite_manual_changes_or_approved_revisions()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);var service=new ContractService(new FixedUser(f.User),f.Db);var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"准备修改");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);await service.SaveAsync(EditContract(s.Contract,"同事已改正文"),Guid.NewGuid());await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal("superseded",(await s.Agent.GetAsync(c)).Proposals.Single().State);var saved=await service.GetAsync(s.Contract.Id);Assert.Equal("同事已改正文",saved.Terms);
  c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"重新准备修改");p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);await service.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid()),"approve");await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal("superseded",(await s.Agent.GetAsync(c)).Proposals.Single().State);
  c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"修改已批准合同");Assert.Empty((await s.Agent.GetAsync(c)).Proposals);saved=await service.GetAsync(saved.Id);Assert.Equal("approved",saved.Status);Assert.Equal("同事已改正文",saved.Terms);
 });
 [PostgreSqlFact]public Task Contract_update_checks_write_scope_separately_and_revocation_hides_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="contract-agent");role.Grants.RemoveAll(g=>g.Permission is "contract.view" or "contract.amount.read");role.Grants.Add(new("contract.view",DataScope.All));role.Grants.Add(new("contract.amount.read",DataScope.All));await f.Workspace.SaveRoleAsync(role);
  await f.Sql.ExecuteAsync("UPDATE contracts SET owner_id=@owner WHERE id=@id",new{owner=f.User,id=s.Contract.Id});var c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"可读但不可写");AssertRejectedTurn(await s.Agent.GetAsync(c),s.Model.Rejection);
  await f.Sql.ExecuteAsync("UPDATE contracts SET owner_id=@owner WHERE id=@id",new{owner=s.User,id=s.Contract.Id});c=await s.Agent.CreateAsync();await s.Agent.SendAsync(c,Guid.NewGuid(),"准备修改");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants.RemoveAll(g=>g.Permission=="contract.amount.read");await f.Workspace.SaveRoleAsync(role);Assert.All((await s.Agent.GetAsync(c)).Turns,t=>{Assert.True(t.ContentRestricted);Assert.Empty(t.Answer);});Assert.Empty((await s.Agent.GetAsync(c)).Events);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal(s.Contract.Version,(await new ContractService(new FixedUser(f.User),f.Db).GetAsync(s.Contract.Id)).Version);
 });
 [PostgreSqlFact]public Task Contract_update_group_uses_existing_owner_scope_and_any_authorized_member_can_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);var editor=await GroupUser(f,"contract-editor",[new("contract.view",DataScope.All),new("contract.write",DataScope.All),new("contract.amount.read",DataScope.All)]);var edit=new AgentService(new FixedUser(editor.Id),f.Db,new ProposalRequestModel(s.Model));await edit.SetPreferenceAsync("direct");var group=await s.Agent.CreateGroupAsync(new(Guid.NewGuid(),"核对现有合同",[editor.Id]));await s.Agent.SendAsync(group,Guid.NewGuid(),"请协作人修改条款",executorUserId:editor.Id);var p=Assert.Single((await s.Agent.GetAsync(group)).Proposals);await s.Agent.ConfirmAsync(group,p.Id,p.Hash);await edit.ConfirmAsync(group,p.Id,p.Hash);var saved=await new ContractService(new FixedUser(s.User),f.Db).GetAsync(s.Contract.Id);Assert.Equal(s.User,saved.OwnerId);Assert.Equal("新交付条款",saved.Terms);
  s.Model.Changes=new{terms="第二次修改"};await s.Agent.SendAsync(group,Guid.NewGuid(),"继续修改",executorUserId:editor.Id);p=(await s.Agent.GetAsync(group)).Proposals.Last();var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="contract-agent");role.Grants.RemoveAll(g=>g.Permission=="contract.amount.read");await f.Workspace.SaveRoleAsync(role);var hidden=await s.Agent.GetAsync(group);Assert.Empty(hidden.Proposals);Assert.All(hidden.Turns,t=>Assert.Empty(t.Answer));await Assert.ThrowsAsync<RuleViolation>(()=>edit.ConfirmAsync(group,p.Id,p.Hash));Assert.Equal("新交付条款",(await new ContractService(new FixedUser(f.User),f.Db).GetAsync(saved.Id)).Terms);
 });
 [PostgreSqlFact]public Task Contract_update_cancel_expiry_and_new_messages_never_change_saved_document()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);
  foreach(var mode in new[]{"cancel","expire","message"}){var c=await s.Agent.CreateAsync();s.Model.Mode="normal";await s.Agent.SendAsync(c,Guid.NewGuid(),"准备修改");var p=Assert.Single((await s.Agent.GetAsync(c)).Proposals);if(mode=="cancel")await s.Agent.CancelProposalAsync(c,p.Id);else if(mode=="expire")await f.Sql.ExecuteAsync("UPDATE agent_proposals SET expires_at=now()-interval '1 second' WHERE id=@Id",p);else{s.Model.Mode="text";await s.Agent.SendAsync(c,Guid.NewGuid(),"确认，直接保存");var retained=Assert.Single((await s.Agent.GetAsync(c)).Proposals);Assert.Equal("pending",retained.State);Assert.Equal(p.Hash,retained.Hash);}if(mode!="message")await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(c,p.Id,p.Hash));}
  var saved=await new ContractService(new FixedUser(s.User),f.Db).GetAsync(s.Contract.Id);Assert.Equal(s.Contract.Terms,saved.Terms);Assert.Equal(s.Contract.Version,saved.Version);
 });
 [PostgreSqlFact]public Task Approved_contract_contact_uses_existing_proposal_and_preserves_state_with_scope_and_version_checks()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);var contracts=new ContractService(new FixedUser(f.User),f.Db);
  await contracts.ActAsync(new(s.Contract.Id,s.Contract.Version,Guid.NewGuid()),"approve");var before=await contracts.GetAsync(s.Contract.Id);
  s.Model.Changes=new{contact=new{id=(Guid?)null,name="周归胜",phone="13800000008",email=""}};
  var chat=await s.Agent.CreateAsync();await s.Agent.SendAsync(chat,Guid.NewGuid(),"补充合同商务联系人");var proposal=Assert.Single((await s.Agent.GetAsync(chat)).Proposals);
  var preview=JsonSerializer.Deserialize<AgentContractUpdatePreview>(proposal.PreviewJson)!;Assert.Equal("周归胜",preview.After.Contact!.Name);Assert.Equal(before.BusinessContact,(await contracts.GetAsync(before.Id)).BusinessContact);
  await s.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);await s.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var saved=await contracts.GetAsync(before.Id);
  Assert.Equal("approved",saved.Status);Assert.Equal(before.Version+1,saved.Version);Assert.Equal(before.Revision,saved.Revision);Assert.Equal(before.Terms,saved.Terms);Assert.Equal("周归胜",saved.ContactName);
  s.Model.Changes=new{contact=new{id=(Guid?)null,name="第二位",phone="123",email=""},terms="混入正文变更"};chat=await s.Agent.CreateAsync();await s.Agent.SendAsync(chat,Guid.NewGuid(),"混合修改");Assert.Empty((await s.Agent.GetAsync(chat)).Proposals);
  s.Model.Changes=new{contact=new{id=(Guid?)null,name="第二位",phone="123",email=""}};chat=await s.Agent.CreateAsync();await s.Agent.SendAsync(chat,Guid.NewGuid(),"再次更正联系人");proposal=Assert.Single((await s.Agent.GetAsync(chat)).Proposals);
  var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="contract-agent");role.Grants.RemoveAll(g=>g.Permission=="contract.write");await f.Workspace.SaveRoleAsync(role);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));Assert.Equal(saved.Version,(await contracts.GetAsync(before.Id)).Version);
 });
 [PostgreSqlFact]public Task Contract_title_correction_reuses_proposals_after_approval_and_rejects_mixed_commercial_changes()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var s=await ContractUpdateSetup(f);var service=new ContractService(new FixedUser(f.User),f.Db);
  await service.ActAsync(new(s.Contract.Id,s.Contract.Version,Guid.NewGuid()),"approve");var before=await service.GetAsync(s.Contract.Id);
  s.Model.Changes=new{title="客户 · 业务标题纠错"};var chat=await s.Agent.CreateAsync();await s.Agent.SendAsync(chat,Guid.NewGuid(),"只纠正合同业务标题");
  var proposal=Assert.Single((await s.Agent.GetAsync(chat)).Proposals);var preview=JsonSerializer.Deserialize<AgentContractUpdatePreview>(proposal.PreviewJson)!;
  Assert.Equal(before.Title,preview.Before.Title);Assert.Equal("客户 · 业务标题纠错",preview.After.Title);Assert.Equal(before.Title,(await service.GetAsync(before.Id)).Title);
  await s.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);await s.Agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var saved=await service.GetAsync(before.Id);Assert.Equal(preview.After.Title,saved.Title);Assert.Equal("approved",saved.Status);Assert.Equal(before.Version+1,saved.Version);Assert.Equal(before.Terms,saved.Terms);Assert.Equal(before.Amount,saved.Amount);
  s.Model.Changes=new{title="夹带改动",terms="新商业条款"};chat=await s.Agent.CreateAsync();await s.Agent.SendAsync(chat,Guid.NewGuid(),"修改标题及条款");Assert.Empty((await s.Agent.GetAsync(chat)).Proposals);
 });
 sealed class ContractUpdateBrain(Contract contract):IAgentModel
 {
  public string? Rejection;public string Mode="normal";public object Changes=new{terms="新交付条款"};public string[] Tools=[];
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   // 记录每次真正暴露的定义，包括按需加载后的请求。
   Tools=tools.Select(t=>t.Name).ToArray();
   Rejection=RejectedReceiptStatus(messages);if(Rejection is not null)return Task.FromResult(new AgentModelReply("必要信息未明确或参数无效，请补充后再准备。"));
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("已核对工具结果，请确认卡片，尚未保存。"));
   var list=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(list,m=>m.GetProperty("role").GetString()=="user");var replies=list.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();var step=replies.Length;
   AgentModelReply Call(string name,object args)=>new("",new("contract-update-"+step,name,JsonSerializer.Serialize(args)));
   if(Mode=="text")return Task.FromResult(new AgentModelReply("请在差异卡确认，聊天消息不写入。"));
   if(step==0)return Task.FromResult(Call("search_contracts",new{search=contract.Number,page=1}));if(step==1&&Mode!="unread")return Task.FromResult(Call("get_contract",new{id=contract.Id}));

   if(Mode=="duplicate")return Task.FromResult(new AgentModelReply("",new("dup","prepare_contract_update","{\"contractId\":\""+contract.Id+"\",\"changes\":{\"terms\":\"one\",\"terms\":\"two\"}}")));
   return Task.FromResult(Call("prepare_contract_update",Mode=="caller-version"?(object)new{contractId=contract.Id,version=999,changes=Changes}:new{contractId=Mode=="guessed"?Guid.NewGuid():contract.Id,changes=Changes}));
  }
 }
}
