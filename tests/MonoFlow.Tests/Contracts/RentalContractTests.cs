using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Independent_rental_draft_reuses_contract_snapshots_printing_and_workflow_without_an_order()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var current=new FixedUser(f.User);var service=new ContractService(current,f.Db);
  var parties=new SigningPartyService(current,f.Db);var party=new SigningParty{Label="出租主体",Default=true,Profile=new(){Name="示例仪器科技有限公司",Contact="出租方商务",Phone="010-00000000",Address="示例市示例路1号"}};await parties.SaveAsync(party,Guid.NewGuid());
  var input=new ContractDraft{IndependentRental=true,CustomerId=f.Customer,Title="超声螺栓监测设备租赁合同",SigningPartyId=party.Id,Contact=new(null,"承租方联系人","13800000000",""),EffectiveFrom=BusinessDate.Today,EffectiveTo=BusinessDate.Today.AddMonths(3),Terms="租赁设备于承租方指定场地使用；交付、归还与费用结算按双方书面约定办理。",Lines=[new(){ProductId=f.Product,Quantity=2,Description="包含标准信号线缆"}]};
  var key=Guid.NewGuid();await service.SaveAsync(input,key);await service.SaveAsync(input,key);var saved=await service.GetAsync(input.Id);
  Assert.True(saved.IndependentDraft);Assert.False(saved.DirectArchive);Assert.Null(saved.OrderId);Assert.Null(saved.Amount);Assert.Equal("draft",saved.Status);Assert.Equal("rental",saved.BusinessKind);Assert.Equal("承租方联系人",saved.ContactName);Assert.Single(saved.Lines);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var flow=new DocumentFlowService(current,f.Db);Assert.Contains((await flow.GetAvailableActionsAsync(new("contract",saved.Id))).Select(a=>a.Code),code=>code=="approve");
  var source=await f.Db.RunAsync(async db=>await DocumentPrintService.Source(db,await db.ActorAsync(f.User),new("contract",saved.Id)));Assert.Equal("",source.Data.Fields["contract.total"]);
  var path=Path.GetFullPath("../../../../../docs/打印模板/租赁合同模板.docx",AppContext.BaseDirectory);var bytes=File.ReadAllBytes(path);var structure=new OfficeTemplateInspector().Inspect(path,bytes);var mapping=TemplatePlaceholders.Read("contract",structure)!;
  var rendered=new OfficeTemplateRenderer().Render("docx","contract",bytes,mapping,source.Data);Assert.Contains(saved.Number,DocumentPrintTests.Text(rendered));Assert.DoesNotContain("机械工业通用零部件",DocumentPrintTests.Text(rendered));
  await service.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid()),"approve");saved=await service.GetAsync(saved.Id);Assert.Equal("approved",saved.Status);
  var correction=ContractService.Draft(saved);correction.Title="更正租赁业务标题";correction.Contact=new(null,"更正联系人","13900000000","");await service.SaveAsync(correction,Guid.NewGuid());saved=await service.GetAsync(saved.Id);Assert.Equal("approved",saved.Status);Assert.Equal("更正联系人",saved.ContactName);Assert.Equal("更正租赁业务标题",saved.Title);
  await service.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid()),"revise");saved=await service.GetAsync(saved.Id);Assert.Equal(2,saved.Revision);Assert.True(saved.IndependentDraft);Assert.Single(saved.Lines);Assert.Null(saved.Amount);
  var draft=ContractService.Draft(saved);draft.Amount=4200;draft.Payments=[new(){Label="租金",Trigger="约定日期",DueDate=BusinessDate.Today.AddDays(7),Amount=4200}];await service.SaveAsync(draft,Guid.NewGuid());saved=await service.GetAsync(saved.Id);Assert.Equal(4200,saved.Amount);
  draft=ContractService.Draft(saved);draft.CustomerId=Guid.NewGuid();await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(draft,Guid.NewGuid()));
  await service.CancelAsync(new(saved.Id,saved.Version,Guid.NewGuid(),Note:"停止本次拟稿"));Assert.Equal("cancelled",(await service.GetAsync(saved.Id)).Status);
 });
 [PostgreSqlFact]public Task Xiaoyi_prepares_and_confirms_independent_rental_through_existing_contract_tool()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=await f.Sql.QuerySingleAsync<(Guid Id,long Version)>("SELECT id,version FROM product_specifications WHERE product_id=@Product AND is_default",new{f.Product});
  var prepared=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}),("prepare_contract",new{orderId=(Guid?)null,customerId=f.Customer,date=BusinessDate.Today,title="设备租赁合同",externalNumber="",effectiveFrom=BusinessDate.Today,effectiveTo=BusinessDate.Today.AddMonths(1),terms="按双方约定登记设备租赁，不自动计租。",amount=(decimal?)null,payments=Array.Empty<object>(),lines=new[]{new{productId=f.Product,specificationId=sku.Id,quantity=2}}}));
  var preview=JsonSerializer.Deserialize<AgentContractPreview>(prepared.Proposal.PreviewJson)!;Assert.True(preview.IndependentRental);Assert.Null(preview.Amount);
  await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);var proposal=Assert.Single((await prepared.Agent.GetAsync(prepared.Chat)).Proposals);Assert.Equal("confirmed",proposal.State);
  var saved=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(proposal.ResultId!.Value);Assert.True(saved.IndependentDraft);Assert.False(saved.DirectArchive);Assert.Equal("draft",saved.Status);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var update=await PrepareSequence(f,("get_contract",new{id=saved.Id}),("prepare_contract_update",new{contractId=saved.Id,changes=new{terms="补充归还时须共同核对设备状态。",payments=Array.Empty<object>()}}));
  await update.Agent.ConfirmAsync(update.Chat,update.Proposal.Id,update.Proposal.Hash);
  saved=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(saved.Id);Assert.Equal("补充归还时须共同核对设备状态。",saved.Terms);Assert.Null(saved.Amount);
 });
 [PostgreSqlFact]public Task Rental_archive_preserves_signing_party_contact_and_period_snapshots_without_assuming_defaults()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var parties=new SigningPartyService(new FixedUser(f.User),f.Db);
  var party=new SigningParty{Label="租赁主体",Default=true,Profile=new(){Name="出租公司",Contact="我方商务",Phone="010-12345678",BankAccount="00123456"}};await parties.SaveAsync(party,Guid.NewGuid());
  var service=new ContractService(new FixedUser(f.User),f.Db);var input=new ContractArchiveInput{CustomerId=f.Customer,Title="客户 · 设备租赁",BusinessKind="rental",SigningPartyId=party.Id,Contact=new(null,"客户商务","13800000000","buyer@example.com"),CounterpartySigner="客户签署人",CounterpartySignerTitle="经理",EffectiveFrom=BusinessDate.Today,EffectiveTo=BusinessDate.Today.AddDays(30)};
  await service.ArchiveAsync(input,Guid.NewGuid(),"租赁.pdf",ArchivePdf());var saved=await service.GetAsync(input.Id);
  Assert.Equal("rental",saved.BusinessKind);Assert.Null(saved.Amount);Assert.Equal("出租公司",saved.SigningParty!.Name);Assert.Equal("客户商务",saved.ContactName);Assert.Equal("13800000000",saved.ContactPhone);Assert.Equal(input.EffectiveTo,saved.EffectiveTo);Assert.Equal("客户签署人",saved.CounterpartySigner);
  party=(await parties.ListAsync()).Single();party.Profile=new(){Name="更新后的公司"};await parties.SaveAsync(party,Guid.NewGuid());Assert.Equal("出租公司",(await service.GetAsync(input.Id)).SigningParty!.Name);
  Assert.Single((await service.PageAsync(new(){BusinessKind="rental",CustomerId=f.Customer})).Items);Assert.Empty((await service.PageAsync(new(){BusinessKind="sale"})).Items);
  var other=new ContractArchiveInput{CustomerId=f.Customer,Title="历史协议"};await service.ArchiveAsync(other,Guid.NewGuid(),"历史.pdf",new MemoryStream(System.Text.Encoding.ASCII.GetBytes("%PDF-1.7 other-original")));
  var unknown=await service.GetAsync(other.Id);Assert.Null(unknown.SigningPartyId);Assert.Empty(unknown.ContactName);Assert.Equal("other",unknown.BusinessKind);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.ArchiveAsync(new(){CustomerId=f.Customer,Title="错误租期",EffectiveFrom=BusinessDate.Today,EffectiveTo=BusinessDate.Today.AddDays(-1)},Guid.NewGuid(),"合同.pdf",ArchivePdf()));
 });
 [PostgreSqlFact]public Task Rental_contract_supports_multiple_loans_and_partial_returns_without_inheriting_contract_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var contracts=new ContractService(new FixedUser(f.User),f.Db);var archive=new ContractArchiveInput{CustomerId=f.Customer,Title="租赁合同",BusinessKind="rental"};await contracts.ArchiveAsync(archive,Guid.NewGuid(),"租赁.pdf",ArchivePdf());
  var service=new LoanService(new FixedUser(f.User),f.Db);
  LoanDraft Draft()=>new(){CustomerId=f.Customer,Purpose="rental",ContractId=archive.Id,Reason="设备租赁",DueDate=BusinessDate.Today.AddDays(30),Lines=[new(){ProductId=f.Product,Quantity=2}]};
  var id=await service.CreateAsync(Draft(),Guid.NewGuid());await service.CreateAsync(Draft(),Guid.NewGuid());Assert.Equal(2,(await service.PageAsync(new(){ContractId=archive.Id,Purpose="rental"})).Total);Assert.Empty((await service.PageAsync(new(){Purpose="borrow"})).Items);
  var loan=await service.GetAsync(id);Assert.Equal(archive.Id,loan.ContractId);Assert.NotEmpty(loan.ContractNumber);
  var operatorUser=await GroupUser(f,"rental-logistics",[new("loan.view",DataScope.All),new("loan.return",DataScope.All)]);var logistics=new LoanService(new FixedUser(operatorUser.Id),f.Db);
  Assert.Empty((await logistics.GetAsync(id)).ContractNumber);await Assert.ThrowsAsync<RuleViolation>(()=>logistics.PageAsync(new(){ContractId=archive.Id}));
  await logistics.ReturnAsync(new(id,loan.Version,Guid.NewGuid(),BusinessDate.Today,"部分归还",new(){{loan.Lines[0].Id,1}}));loan=await service.GetAsync(id);Assert.Equal(1,loan.Lines[0].Outstanding);Assert.Equal("rental",loan.Purpose);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM orders)+(SELECT count(*) FROM shipments)"));
  await f.Sql.ExecuteAsync("UPDATE contracts SET business_kind='other' WHERE id=@Id",new{archive.Id});await Assert.ThrowsAsync<RuleViolation>(()=>service.CreateAsync(Draft(),Guid.NewGuid()));
  await f.Sql.ExecuteAsync("UPDATE contracts SET business_kind='rental' WHERE id=@Id",new{archive.Id});
  var invalid=Draft();invalid.CustomerId=Guid.NewGuid();await Assert.ThrowsAsync<RuleViolation>(()=>service.CreateAsync(invalid,Guid.NewGuid()));
 });
 [PostgreSqlFact]public Task Xiaoyi_rental_archive_and_linked_loan_share_one_atomic_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"租赁.pdf",ArchivePdf());
  var steps=new object[]{new{key="archive",tool="prepare_contract_archive",dependsOn=Array.Empty<string>(),arguments=(object)new{customerId=f.Customer,fileId=file,title="客户 · 租赁合同",date=BusinessDate.Today,businessKind="rental",contact=new{id=(Guid?)null,name="租赁联系人",phone="13800000000",email=""}}},new{key="loan",tool="prepare_loan",dependsOn=new[]{"archive"},arguments=(object)new{customerId=f.Customer,contractId=new Dictionary<string,string>{{"$ref","archive.id"}},purpose="rental",loanDate=BusinessDate.Today,dueDate=BusinessDate.Today.AddDays(30),reason="按合同交出设备",lines=new[]{new{productId=f.Product,quantity=2}}}}};
  var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("prepare_operations",new{steps}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"归档租赁合同并登记租用设备");var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,brain.Feedback+view.Turns.Last().Error);var p=view.Proposals.Single();
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM contracts)+(SELECT count(*) FROM loans)"));await agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.Equal("confirmed",Assert.Single((await agent.GetAsync(chat)).Proposals).State);
  var contract=Assert.Single((await new ContractService(new FixedUser(f.User),f.Db).PageAsync(new())).Items);Assert.Equal("租赁联系人",contract.ContactName);var loan=Assert.Single((await new LoanService(new FixedUser(f.User),f.Db).PageAsync(new())).Items);Assert.Equal(contract.Id,(await new LoanService(new FixedUser(f.User),f.Db).GetAsync(loan.Id)).ContractId);
 });
 [PostgreSqlFact]public Task Xiaoyi_can_link_a_searched_archive_with_unknown_amount_and_read_its_party()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var parties=new SigningPartyService(new FixedUser(f.User),f.Db);var party=new SigningParty{Label="出租方",Profile=new(){Name="出租企业"}};await parties.SaveAsync(party,Guid.NewGuid());
  var archive=new ContractArchiveInput{CustomerId=f.Customer,Title="设备租赁",BusinessKind="rental",SigningPartyId=party.Id};await new ContractService(new FixedUser(f.User),f.Db).ArchiveAsync(archive,Guid.NewGuid(),"租赁.pdf",ArchivePdf());
  var prepared=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("search_contracts",new{search="设备租赁",page=1}),("prepare_loan",new{customerId=f.Customer,contractId=archive.Id,purpose="rental",loanDate=BusinessDate.Today,dueDate=BusinessDate.Today.AddDays(7),reason="合同租用",lines=new[]{new{productId=f.Product,quantity=1}}}));await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);
  var brain=new OperationSequenceBrain(("get_contract",new{id=archive.Id}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查看合同主体");Assert.Contains("出租企业",JsonDocument.Parse(brain.Feedback).RootElement.GetProperty("content").GetString());Assert.Contains("rental",brain.Feedback);
 });
}
