using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static (string Tool,object Args) AliasList(Guid? product,string status="all")=>("list_product_aliases",new{productId=product,status,search="",page=1});
 [PostgreSqlFact]
 public Task Product_alias_submit_approve_disable_and_reject_use_shared_business_rules()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var s=await PrepareSequence(f,("search_products",new{search="AGENT-P"}),("prepare_product_alias_submission",new{productId=f.Product,term="客户叫法",source="客户邮件"}));
  Assert.Empty((await f.Workspace.AliasPageAsync(new(){ProductId=f.Product,Status="all"})).Items);
  await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
  var submission=Assert.Single((await f.Workspace.AliasPageAsync(new(){ProductId=f.Product})).Items);Assert.Empty(await f.Workspace.ResolveAsync("客户叫法"));
  s=await PrepareSequence(f,AliasList(f.Product),("prepare_product_alias_review",new{submissionId=submission.Id,approve=true,productId=f.Product,reason="已核对产品",acknowledgeAmbiguity=false}));
  Assert.Empty(await f.Workspace.ResolveAsync("客户叫法"));await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);Assert.Equal(f.Product,Assert.Single(await f.Workspace.ResolveAsync("客户叫法")).Id);
  s=await PrepareSequence(f,AliasList(f.Product),("prepare_product_alias_disable",new{productId=f.Product,term="客户叫法",reason="不再使用"}));
  Assert.Single(await f.Workspace.ResolveAsync("客户叫法"));await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);Assert.Empty(await f.Workspace.ResolveAsync("客户叫法"));Assert.Equal("approved",Assert.Single((await f.Workspace.AliasPageAsync(new(){ProductId=f.Product,Status="all"})).Items).Status);
  var rejected=new AliasSubmission{Term="错误叫法",Source="邮件"};await f.Workspace.SubmitAliasAsync(rejected);
  s=await PrepareSequence(f,AliasList(null),("prepare_product_alias_review",new{submissionId=rejected.Id,approve=false,productId=(Guid?)null,reason="无法对应型号",acknowledgeAmbiguity=false}));await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);
  Assert.Equal("rejected",(await f.Workspace.AliasPageAsync(new(){Status="all"})).Items.Single(x=>x.Id==rejected.Id).Status);
 });
 [PostgreSqlFact]
 public Task Product_alias_batch_reuses_submission_and_commits_atomically_in_automatic_mode()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var steps=new object[]{new{key="alias",tool="prepare_product_alias_submission",dependsOn=Array.Empty<string>(),arguments=(object)new{productId=f.Product,term="组合别名",source="用户说明"}},new{key="review",tool="prepare_product_alias_review",dependsOn=new[]{"alias"},arguments=(object)new{submissionId=new Dictionary<string,string>{{"$ref","alias.id"}},approve=true,productId=f.Product,reason="已核对",acknowledgeAmbiguity=false}}};
  var brain=new OperationSequenceBrain(AliasList(f.Product),("prepare_operations",new{steps}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"登记并批准叫法");
  var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);Assert.Equal("confirmed",proposal.State);Assert.Equal("batch",proposal.Operation);Assert.Equal(f.Product,Assert.Single(await f.Workspace.ResolveAsync("组合别名")).Id);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_alias_submissions WHERE term='组合别名'"));
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action IN ('product.alias.submit','product.alias.approve')"));
 });
 [PostgreSqlFact]
 public Task Product_alias_batch_updates_versions_and_rolls_back_failed_steps()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var pending=new AliasSubmission{ProductId=f.Product,Term="连续叫法",Source="测试"};await f.Workspace.SubmitAliasAsync(pending);
  var steps=new object[]{new{key="review",tool="prepare_product_alias_review",dependsOn=Array.Empty<string>(),arguments=(object)new{submissionId=pending.Id,approve=true,productId=f.Product,reason="先启用",acknowledgeAmbiguity=false}},new{key="disable",tool="prepare_product_alias_disable",dependsOn=new[]{"review"},arguments=(object)new{productId=f.Product,term="连续叫法",reason="再停用"}}};
  var prepared=await PrepareSequence(f,AliasList(f.Product),("prepare_operations",new{steps}));
  Assert.Equal("pending",Assert.Single((await f.Workspace.AliasPageAsync(new(){ProductId=f.Product})).Items).Status);
  await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);Assert.Empty(await f.Workspace.ResolveAsync("连续叫法"));Assert.Equal("approved",Assert.Single((await f.Workspace.AliasPageAsync(new(){ProductId=f.Product,Status="all"})).Items).Status);
  var broken=new object[]{new{key="submit",tool="prepare_product_alias_submission",dependsOn=Array.Empty<string>(),arguments=(object)new{productId=f.Product,term="不能留下",source="测试"}},new{key="disable",tool="prepare_product_alias_disable",dependsOn=new[]{"submit"},arguments=(object)new{productId=f.Product,term="不存在的别名",reason="失败项"}}};
  var brain=new OperationSequenceBrain(AliasList(f.Product),("prepare_operations",new{steps=broken}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"校验整组操作");
  Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.DoesNotContain((await f.Workspace.AliasPageAsync(new(){ProductId=f.Product,Status="all"})).Items,x=>x.Term=="不能留下");
 });
 [PostgreSqlFact]
 public Task Product_alias_conflicts_require_explicit_ambiguity_and_preserve_other_products()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var original=await f.Workspace.ProductAsync(f.Product);var second=new Product{Code="OTHER-P",Name="另一个型号",CategoryId=original.CategoryId};await f.Workspace.SaveProductAsync(second);
  var pending=new AliasSubmission{ProductId=second.Id,Term=original.Code,Source="同名叫法"};await f.Workspace.SubmitAliasAsync(pending);
  async Task<(AgentService Agent,Guid Chat)> Prepare(bool allow){var brain=new OperationSequenceBrain(AliasList(second.Id),("prepare_product_alias_review",new{submissionId=pending.Id,approve=true,productId=second.Id,reason="核对同名",acknowledgeAmbiguity=allow}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对叫法");return(agent,chat);}
  var failed=await Prepare(false);Assert.Empty((await failed.Agent.GetAsync(failed.Chat)).Proposals);Assert.Single(await f.Workspace.ResolveAsync(original.Code));
  var allowed=await Prepare(true);var p=Assert.Single((await allowed.Agent.GetAsync(allowed.Chat)).Proposals);await allowed.Agent.ConfirmAsync(allowed.Chat,p.Id,p.Hash);Assert.Equal(2,(await f.Workspace.ResolveAsync(original.Code)).Count);
  var s=await PrepareSequence(f,AliasList(second.Id),("prepare_product_alias_disable",new{productId=second.Id,term=original.Code,reason="取消同名"}));await s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash);Assert.Equal(f.Product,Assert.Single(await f.Workspace.ResolveAsync(original.Code)).Id);
 });
 [PostgreSqlFact]
 public Task Product_alias_stale_submission_and_revoked_permission_cannot_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var pending=new AliasSubmission{ProductId=f.Product,Term="过期叫法",Source="测试"};await f.Workspace.SubmitAliasAsync(pending);
  var s=await PrepareSequence(f,AliasList(f.Product),("prepare_product_alias_review",new{submissionId=pending.Id,approve=true,productId=f.Product,reason="核对",acknowledgeAmbiguity=false}));var current=Assert.Single((await f.Workspace.AliasPageAsync(new(){ProductId=f.Product})).Items);
  await f.Workspace.ReviewAliasAsync(current.Id,current.Version,null,false,"其他人员已拒绝",false);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.Empty(await f.Workspace.ResolveAsync("过期叫法"));
  s=await PrepareSequence(f,AliasList(f.Product),("prepare_product_alias_submission",new{productId=f.Product,term="授权叫法",source="测试"}));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.alias.submit'");await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,s.Proposal.Id,s.Proposal.Hash));Assert.DoesNotContain((await f.Workspace.AliasPageAsync(new(){ProductId=f.Product,Status="all"})).Items,x=>x.Term=="授权叫法");
 });
 [PostgreSqlFact]
 public Task Product_alias_queue_permissions_and_history_are_preserved()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var reader=await GroupUser(f,"alias-reader",[new("product.view",DataScope.All),new("product.alias.review",DataScope.All)]);
  var brain=new OperationSequenceBrain(AliasList(null));var agent=new AgentService(new FixedUser(reader.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查看审核队列");Assert.False(Assert.Single((await agent.GetAsync(chat)).Turns).ContentRestricted);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id IN (SELECT role_id FROM user_roles WHERE user_id=@Id) AND permission='product.alias.review'",new{reader.Id});Assert.True(Assert.Single((await agent.GetAsync(chat)).Turns).ContentRestricted);
 });
 [Fact]
 public void Product_alias_tools_have_distinct_permissions_and_share_prepare_contract()
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"submitter",true,[new("product.view",DataScope.All),new("product.alias.submit",DataScope.All)]);var tools=AgentService.AvailableTools(actor);
  Assert.Contains(tools,t=>t.Name=="list_product_aliases");var submit=Assert.Single(tools,t=>t.Name=="prepare_product_alias_submission");Assert.Equal(AgentToolEffect.Prepare,submit.Effect);Assert.True(submit.Schema.GetProperty("properties").TryGetProperty("expectedHash",out _));
  Assert.DoesNotContain(tools,t=>t.Name is "prepare_product_alias_review" or "prepare_product_alias_disable");
 }
}
