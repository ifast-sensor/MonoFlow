using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact] public Task Customer_codes_generate_for_full_and_quick_creation_skip_used_codes_and_preserve_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var prefix="C"+BusinessDate.Today.Year;
  await f.Workspace.SaveCustomerAsync(new(){Code=prefix+"0001",Name="手工占号客户",Active=false});
  var customer=new Customer{Name="页面自动编码客户"};await f.Workspace.SaveCustomerAsync(customer);
  var saved=await f.Workspace.CustomerAsync(customer.Id);Assert.Equal(prefix+"0002",saved.Code);
  var key=Guid.NewGuid();var input=new SalesCustomerCreate("","快捷自动编码客户");var quick=await f.Workspace.CreateSalesCustomerAsync(key,input);
  Assert.Equal(quick,await f.Workspace.CreateSalesCustomerAsync(key,input));Assert.Equal(prefix+"0003",(await f.Workspace.CustomerAsync(quick)).Code);
  Assert.Equal(saved.Code,await f.Workspace.CheckCustomerCodeAsync(saved.Id," "+saved.Code.ToLowerInvariant()+" "));
  Assert.Equal("",await f.Workspace.CheckCustomerCodeAsync(Guid.NewGuid(),""));
  var conflict=await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.CheckCustomerCodeAsync(saved.Id,prefix+"0001"));Assert.Equal("customer_code_conflict",conflict.Code);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveCustomerAsync(new(){Code=saved.Code.ToLowerInvariant(),Name="重复客户"}));
  var sales=new SalesService(new FixedUser(f.User),f.Db);var quote=new QuoteDraft{CustomerId=saved.Id,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,TaxRate=0}]};
  await sales.SaveQuoteAsync(quote,Guid.NewGuid());var oldCode=saved.Code;saved.Code="customer-custom";await f.Workspace.SaveCustomerAsync(saved);
  Assert.Equal("CUSTOMER-CUSTOM",(await f.Workspace.CustomerAsync(saved.Id)).Code);
  var existing=await sales.QuoteAsync(quote.Id);Assert.Equal(saved.Id,existing.CustomerId);Assert.Equal(oldCode,existing.CustomerCode);
  saved=await f.Workspace.CustomerAsync(saved.Id);saved.Code="";await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.SaveCustomerAsync(saved));
  Assert.Equal(3,await f.Sql.ExecuteScalarAsync<long>("SELECT last_value FROM customer_code_counters"));
 });

 [PostgreSqlFact] public Task Customer_code_allocator_is_concurrent_company_year_scoped_and_expands_beyond_four_digits()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var company=(await f.Workspace.MeAsync()).CompanyId;
  var codes=await Task.WhenAll(Enumerable.Range(0,16).Select(_=>f.Db.RunBusinessAsync(db=>db.AllocateCustomerCodeAsync(company,2026))));
  Assert.Equal(16,codes.Distinct().Count());Assert.Contains("C20260001",codes);Assert.Contains("C20260016",codes);
  Assert.Equal("C20270001",await f.Db.RunBusinessAsync(db=>db.AllocateCustomerCodeAsync(company,2027)));
  var second=Guid.NewGuid();await f.Sql.ExecuteAsync("INSERT INTO companies(id,name) VALUES(@second,'另一公司')",new{second});
  Assert.Equal("C20260001",await f.Db.RunBusinessAsync(db=>db.AllocateCustomerCodeAsync(second,2026)));
  await f.Sql.ExecuteAsync("UPDATE customer_code_counters SET last_value=9999 WHERE company_id=@company AND year=2026",new{company});
  Assert.Equal("C202610000",await f.Db.RunBusinessAsync(db=>db.AllocateCustomerCodeAsync(company,2026)));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunBusinessAsync(db=>db.AllocateCustomerCodeAsync(company,1999)));
  await f.Sql.ExecuteAsync("UPDATE customer_code_counters SET last_value=9223372036854775807 WHERE company_id=@company AND year=2026",new{company});
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunBusinessAsync(db=>db.AllocateCustomerCodeAsync(company,2026)));
 });

 [PostgreSqlFact] public Task Automatic_customer_proposal_keeps_its_code_after_other_creations_and_confirmation_retries()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new SingleMasterBrain(false,"","自动编码待确认客户");var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"新建客户");var p=Assert.Single((await agent.GetAsync(chat)).Proposals);
  var preview=JsonSerializer.Deserialize<SalesCustomerPreview>(p.PreviewJson)!;Assert.Equal("C"+BusinessDate.Today.Year+"0001",preview.Code);
  Assert.Equal(preview.Code,JsonSerializer.Deserialize<SalesCustomerDraft>(p.PayloadJson)!.Input.Code);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE id=@Id",preview));
  await f.Workspace.CreateSalesCustomerAsync(Guid.NewGuid(),new("","另一自动编码客户"));
  var id=await agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.Equal(id,await agent.ConfirmAsync(chat,p.Id,p.Hash));
  Assert.Equal(preview.Code,(await f.Workspace.CustomerAsync(id)).Code);
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<long>("SELECT last_value FROM customer_code_counters"));
 });

 [PostgreSqlFact] public Task Manual_code_claim_after_customer_quote_preview_rejects_the_whole_group()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var steps=new object[]{new{key="customer",tool="prepare_customer",dependsOn=Array.Empty<string>(),arguments=new{name="待确认客户"}},new{key="quote",tool="prepare_quotation",dependsOn=new[]{"customer"},arguments=new{customerCode=new Dictionary<string,string>{{"$ref","customer.code"}},date=BusinessDate.Today,validUntil=BusinessDate.Today.AddMonths(1),terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}}}};
  var flow=await PrepareSequence(f,("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_operations",new{steps}));
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(flow.Proposal.PayloadJson)!;var customer=JsonSerializer.Deserialize<SalesCustomerPreview>(plan.Steps[0].Proposal.PreviewJson)!;
  await f.Workspace.SaveCustomerAsync(new(){Code=customer.Code,Name="手工指定此编码的客户"});
  await Assert.ThrowsAsync<RuleViolation>(()=>flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE name='待确认客户'"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });

 [PostgreSqlFact] public Task Changed_legacy_proposal_cannot_reuse_a_different_framework_approval()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new SingleMasterBrain(false,"","升级前待确认客户")));
  var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"新建客户");var p=Assert.Single((await agent.GetAsync(chat)).Proposals);
  var draft=JsonSerializer.Deserialize<SalesCustomerDraft>(p.PayloadJson)!;var legacy="C-"+draft.Id.ToString("N").ToUpperInvariant();
  p.PayloadJson=JsonSerializer.Serialize(draft with{Input=draft.Input with{Code=""}});p.PreviewJson=JsonSerializer.Serialize(JsonSerializer.Deserialize<SalesCustomerPreview>(p.PreviewJson)! with{Code=legacy});
  p.Hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{Kind=p.Kind,Payload=p.PayloadJson,Preview=p.PreviewJson}))));
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET payload_json=@PayloadJson,preview_json=@PreviewJson,hash=@Hash WHERE id=@Id",p);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,p.Id,p.Hash));Assert.Equal(legacy,JsonSerializer.Deserialize<SalesCustomerPreview>((await agent.GetAsync(chat)).Proposals.Single().PreviewJson)!.Code);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE code=@legacy",new{legacy}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<long>("SELECT last_value FROM customer_code_counters"));
 });
}
