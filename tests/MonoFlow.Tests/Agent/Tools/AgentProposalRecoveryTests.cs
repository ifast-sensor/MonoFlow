using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Proposal_recovery_append_failures_preserve_base_and_corrected_append_saves_atomically()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var parent=await f.Workspace.ProductAsync(f.Product);
  foreach(var fault in new[]{"string-reference","missing-reference","missing-field","unknown-field","unknown-value","domain","stale-hash"}){
   JsonElement original=default;Guid originalId=default;string originalHash="";
   object Step(object args)=>new{key="amend",tool="prepare_product_update",dependsOn=new[]{"product"},arguments=args};
   object Reference()=>new Dictionary<string,string>{{"$ref","product.id"}};
   var brain=new CallbackRepairBrain(
    _=>Task.FromResult(RepairCall("list_product_categories",new{})),
    _=>Task.FromResult(RepairCall("prepare_operations",new{steps=new[]{new{key="product",tool="prepare_product",dependsOn=Array.Empty<string>(),arguments=new{code="RECOVERY-"+fault,name="待确认产品 "+fault,categoryId=parent.CategoryId,unit="个",unitPrice=(decimal?)null}}}})),
    messages=>{
     original=RepairReceipt(messages);originalId=original.GetProperty("outcome").GetProperty("proposalId").GetGuid();originalHash=original.GetProperty("proposalHash").GetString()!;
     object args=fault switch{
      "string-reference"=>new{id=(object)"product.id",changes=new{description="修改后"}},
      "missing-reference"=>new{id=(object)new Dictionary<string,string>{{"$ref","product.missing"}},changes=new{description="修改后"}},
      "missing-field"=>new{changes=new{description="修改后"}},
      "unknown-field"=>new{id=Reference(),changes=new{description="修改后"},unexpected=true},
      "unknown-value"=>new{id=(object?)null,changes=new{description="修改后"}},
      "domain"=>new{id=Reference(),changes=new{unit="非法单位"}},
      _=>new{id=Reference(),changes=new{description="修改后"}}
     };
     return Task.FromResult(RepairCall("prepare_operations",new{appendTo=originalId,expectedHash=fault=="stale-hash"?"stale":originalHash,steps=new[]{Step(args)}}));
    },
    async messages=>{
     var failure=RepairReceipt(messages);Assert.True(failure.GetProperty("activeProposal").GetBoolean());Assert.False(failure.GetProperty("proposalChanged").GetBoolean());Assert.Equal(originalHash,failure.GetProperty("proposalHash").GetString());Assert.Equal(originalId,failure.GetProperty("outcome").GetProperty("proposalId").GetGuid());
     if(fault=="string-reference"){Assert.Equal("$.steps[0].arguments.id",failure.GetProperty("path").GetString());Assert.Contains("$ref",failure.GetProperty("expected").GetString());Assert.Contains("product.id",failure.GetProperty("actual").GetString());}
     if(fault=="missing-reference")Assert.Equal("$.steps[0].arguments.id",failure.GetProperty("path").GetString());
     if(fault=="stale-hash")Assert.Equal("proposal_conflict",failure.GetProperty("code").GetString());
     Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE code=@code",new{code=("RECOVERY-"+fault).ToUpperInvariant()}));
     return RepairCall("prepare_operations",new{appendTo=originalId,expectedHash=originalHash,steps=new[]{Step(new{id=Reference(),changes=new{description="修改后"}})}});
    });
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"分步准备");var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);Assert.Equal(originalId,proposal.Id);Assert.NotEqual(originalHash,proposal.Hash);Assert.Equal(2,JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!.Steps.Count);Assert.DoesNotContain(view.Events,e=>e.Kind=="proposal"&&e.Status=="superseded");
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE code=@code",new{code=("RECOVERY-"+fault).ToUpperInvariant()}));await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,originalHash));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal("修改后",await f.Sql.ExecuteScalarAsync<string>("SELECT description FROM products WHERE code=@code",new{code=("RECOVERY-"+fault).ToUpperInvariant()}));
  }
 });

 [PostgreSqlFact]public Task Batch_children_may_omit_the_control_hash_but_a_value_belongs_to_the_parent()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);Guid parent=default;string hash="";
  object Step(object args)=>new{key="amend",tool="prepare_product_update",dependsOn=Array.Empty<string>(),arguments=args};
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("search_products",new{search="AGENT-P"})),
   _=>Task.FromResult(RepairCall("get_product",new{id=product.Id})),
   _=>Task.FromResult(RepairCall("prepare_operations",new{steps=new[]{Step(new{id=product.Id,expectedHash=(string?)null,changes=new{description="子项控制字段填 null"}})}})),
   messages=>{var prepared=RepairReceipt(messages);Assert.Equal("prepared",prepared.GetProperty("status").GetString());parent=prepared.GetProperty("outcome").GetProperty("proposalId").GetGuid();hash=prepared.GetProperty("proposalHash").GetString()!;
    return Task.FromResult(RepairCall("prepare_operations",new{appendTo=parent,expectedHash=hash,steps=new[]{new{key="second",tool="prepare_product_update",dependsOn=Array.Empty<string>(),arguments=new{id=product.Id,expectedHash="forged-child-hash",changes=new{description="子项带值"}}}}}));},
   messages=>{var failure=RepairReceipt(messages);Assert.Equal("invalid_arguments",failure.GetProperty("status").GetString());
    Assert.Equal("$.steps[0].arguments.expectedHash",failure.GetProperty("path").GetString());Assert.Contains("父级",failure.GetProperty("expected").GetString());
    Assert.True(failure.GetProperty("activeProposal").GetBoolean());Assert.False(failure.GetProperty("proposalChanged").GetBoolean());Assert.Equal(hash,failure.GetProperty("proposalHash").GetString());
    return Task.FromResult(Final("子项哈希被拒绝，整组提案仍是原内容。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"分批准备");
  var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);Assert.Equal(parent,proposal.Id);Assert.Equal(hash,proposal.Hash);Assert.Equal("pending",proposal.State);
  var retained=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!.Steps.Single();Assert.Equal("子项控制字段填 null",JsonSerializer.Deserialize<AgentMaintenanceInput>(retained.Proposal.PayloadJson)!.Changes.GetProperty("description").GetString());Assert.DoesNotContain("子项带值",proposal.PayloadJson);Assert.DoesNotContain("forged-child-hash",proposal.PayloadJson);
 });

 [PostgreSqlFact]public Task Proposal_recovery_failed_replacement_keeps_exact_old_payload_and_can_finish_or_discard()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var parent=await f.Workspace.ProductAsync(f.Product);
  foreach(var discard in new[]{false,true}){
   string oldHash="";Guid oldId=default;
   var brain=new CallbackRepairBrain(
    _=>Task.FromResult(RepairCall("list_product_categories",new{})),
    _=>Task.FromResult(RepairCall("prepare_product",new{code="REPLACE-"+discard,name="原提案 "+discard,categoryId=parent.CategoryId,unit="个",unitPrice=(decimal?)null})),
    messages=>{var receipt=RepairReceipt(messages);oldHash=receipt.GetProperty("proposalHash").GetString()!;oldId=receipt.GetProperty("outcome").GetProperty("proposalId").GetGuid();return Task.FromResult(RepairCall("prepare_product",new{expectedHash=oldHash,name="错误替换",categoryId="not-a-uuid",unit="个",unitPrice=(decimal?)null}));},
    messages=>{var receipt=RepairReceipt(messages);Assert.True(receipt.GetProperty("activeProposal").GetBoolean());Assert.False(receipt.GetProperty("proposalChanged").GetBoolean());Assert.Equal(oldHash,receipt.GetProperty("proposalHash").GetString());return Task.FromResult(discard?RepairCall("discard_proposal",new{}):Final("原提案仍待确认，替换未成功。"));});
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备再核对");var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);Assert.Equal(oldId,proposal.Id);Assert.Equal(oldHash,proposal.Hash);Assert.Equal(discard?"superseded":"pending",proposal.State);Assert.Equal("原提案 "+discard,JsonSerializer.Deserialize<SalesProductPreview>(proposal.PreviewJson)!.Name);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE code=@code",new{code=("REPLACE-"+discard).ToUpperInvariant()}));
   if(discard)await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));else await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  }
 });

 [PostgreSqlFact]public Task Proposal_recovery_retained_card_still_rejects_later_source_or_permission_changes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var permission in new[]{false,true}){
   var product=await f.Workspace.ProductAsync(f.Product);
   var brain=new CallbackRepairBrain(
    _=>Task.FromResult(RepairCall("search_products",new{search="AGENT-P"})),
    _=>Task.FromResult(RepairCall("get_product",new{id=product.Id})),
    _=>Task.FromResult(RepairCall("prepare_product_update",new{id=product.Id,changes=new{description="计划修改"}})),
    _=>Task.FromResult(RepairCall("prepare_product_update",new{id="bad",changes=new{description="失败尝试"}})));
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"修改资料");var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("pending",proposal.State);
   if(permission)await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.write'");else{product.Description="外部修改";await f.Workspace.SaveProductAsync(product);}
   await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));Assert.NotEqual("计划修改",(await f.Workspace.ProductAsync(product.Id)).Description);
  }
 });

 [PostgreSqlFact]public Task Proposal_recovery_unrelated_version_conflict_does_not_invalidate_or_save_retained_plan()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);string hash="";
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("list_product_categories",new{})),
   _=>Task.FromResult(RepairCall("search_products",new{search="AGENT-P"})),
   _=>Task.FromResult(RepairCall("get_product",new{id=product.Id})),
   _=>Task.FromResult(RepairCall("prepare_operations",new{steps=new[]{new{key="newItem",tool="prepare_product",dependsOn=Array.Empty<string>(),arguments=new{code="UNRELATED-P",name="独立新产品",categoryId=product.CategoryId,unit="个",unitPrice=(decimal?)null}}}})),
   async messages=>{hash=RepairReceipt(messages).GetProperty("proposalHash").GetString()!;product.Description="人工修改";await f.Workspace.SaveProductAsync(product);return RepairCall("prepare_product_update",new{expectedHash=hash,id=product.Id,changes=new{description="过时修改"}});},
   async messages=>{var receipt=RepairReceipt(messages);Assert.Equal("version_conflict",receipt.GetProperty("code").GetString());Assert.True(receipt.GetProperty("activeProposal").GetBoolean());Assert.False(receipt.GetProperty("proposalChanged").GetBoolean());Assert.Equal(hash,receipt.GetProperty("proposalHash").GetString());Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE code='UNRELATED-P'"));return Final("独立提案仍待确认，另一个对象的修改失败。" );});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备并核对");var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);Assert.Equal(hash,proposal.Hash);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE code='UNRELATED-P'"));Assert.Equal("人工修改",(await f.Workspace.ProductAsync(product.Id)).Description);
 });
}
