using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Agent;
using MonoFlow.Web.Components.Contracts;
using MonoFlow.Web.Components.Security;
using Xunit;

namespace MonoFlow.Tests;

public sealed class UnifiedSettlementToolTests
{
    static Actor Staff(params string[] codes) => new(Guid.NewGuid(), Guid.NewGuid(), "财务", true,
        codes.Select(code => new Grant(code, DataScope.All)).ToArray());

    [Theory]
    [InlineData("order", "receipt", "write")]
    [InlineData("contract", "receipt", "reverse")]
    [InlineData("order", "invoice", "reverse")]
    [InlineData("contract", "invoice", "write")]
    public void A_single_grant_only_exposes_the_authorized_ledger(string kind, string ledger, string action)
    {
        var grant = $"{kind}.{ledger}.{action}";
        var tool = "prepare_" + ledger;
        var actor = Staff(kind+".view", kind+".amount.read", grant);
        var available = AgentService.AvailableTools(actor);
        Assert.Single(available, t => t.Name == tool);
        Assert.DoesNotContain(available, t => t.Name == (ledger=="receipt"?"prepare_invoice":"prepare_receipt"));
        Assert.DoesNotContain(AgentService.AvailableTools(Staff(kind+".view",grant)), t => t.Name == tool);
        Assert.DoesNotContain(AgentService.AvailableTools(actor with { CustomerId=Guid.NewGuid() }), t => t.Name == tool);
        Assert.Equal(tool, AgentService.ProposalPreparationTool(kind,ledger));
        Assert.Contains(tool, AgentPermissionCapabilities.For(grant).Tools);
    }

    [Fact]
    public async Task Settlement_search_finds_one_authorized_entry_per_ledger()
    {
        var tools=AgentService.AvailableTools(Staff(PermissionCatalog.All.Select(p=>p.Code).ToArray()),true,artifacts:true);
        var catalog=new AgentToolCatalog();
        foreach(var ledger in new[]{"receipt","invoice"}){
            var tool=Assert.Single(tools,t=>t.Name=="prepare_"+ledger);
            Assert.True(tool.InternalAudience);
            Assert.Contains(ledger=="receipt"?"确认历史已收金额":"确认历史已开票金额",tool.Description);
            Assert.Contains("不含本次",tool.Description);
            Assert.DoesNotContain("期初",tool.Description);
            foreach(var kind in new[]{"order","contract"}){
                Assert.DoesNotContain(tools,t=>t.Name==$"prepare_{kind}_{ledger}");
                Assert.True(tool.Schema.GetProperty("properties").TryGetProperty(kind+"Id",out _));
            }
        }
        foreach(var query in new[]{"收款","回款","登记回款","订单回款","合同回款","无合同订单收款","订单到账2500元"})
            Assert.Contains((await catalog.SearchAsync(tools,query)).Tools,t=>t.Name=="prepare_receipt");
        foreach(var query in new[]{"开票","订单开票","合同开票","登记发票"})
            Assert.Contains((await catalog.SearchAsync(tools,query)).Tools,t=>t.Name=="prepare_invoice");
    }

    [Fact]
    public void Settlement_display_preserves_snapshot_fields_and_user_notes()
    {
        const string note = "核实期初";
        var before = JsonSerializer.SerializeToElement(new { });
        var archived = new AgentMaintenancePreview("contract", "archive_import", Guid.NewGuid(), 0, "合同",
            before, JsonSerializer.SerializeToElement(new { 期初已收 = "230.00", note }));
        var displayed = archived.ForDisplay().After;
        Assert.Equal("230.00", displayed.GetProperty("历史已收金额").GetString());
        Assert.False(displayed.TryGetProperty("期初已收", out _));
        Assert.Equal("230.00", archived.After.GetProperty("期初已收").GetString());
        Assert.Equal(note, displayed.GetProperty("note").GetString());

        var reversed = archived with { Operation = "receipt",
            After = JsonSerializer.SerializeToElement(new { 操作 = "冲销回款", 原记录类型 = "核实期初", 备注 = note }) };
        var fields = reversed.ForDisplay().After;
        Assert.Equal("冲销回款", fields.GetProperty("操作").GetString());
        Assert.Equal("历史已收金额", fields.GetProperty("原记录类型").GetString());
        Assert.Equal(note, fields.GetProperty("备注").GetString());
    }

    [Fact]
    public void Four_editor_rows_cover_every_real_grant_once_and_preserve_mixed_scopes()
    {
        var rows=RoleAuthorization.Rows;
        Assert.Equal(PermissionCatalog.All.Select(p=>p.Code).Order(),rows.SelectMany(r=>r.Codes).Order());
        var settlement=rows.Where(r=>RoleAuthorization.Module(r.Code)=="settlement").ToArray();
        Assert.Equal(4,settlement.Length);
        Assert.All(settlement,r=>Assert.Equal(2,r.Codes.Length));
        var role=new RoleInfo{Grants=[new("contract.receipt.write",DataScope.Business)]};
        var payment=settlement.Single(r=>r.Code=="settlement.receipt.write");
        RoleAuthorization.Select(role,payment.Codes,true);
        Assert.Equal(1,RoleAuthorization.SelectedCount(role));
        Assert.Contains(new Grant("contract.receipt.write",DataScope.Business),role.Grants);
        Assert.Contains(new Grant("order.receipt.write",DataScope.Owner),role.Grants);
        RoleAuthorization.Select(role,["order.receipt.write"],false);
        Assert.Equal(new Grant("contract.receipt.write",DataScope.Business),Assert.Single(role.Grants));
    }
}

public sealed partial class AgentConversationTests
{
 [Fact]
 public async Task Settlement_role_editor_displays_partial_grants_without_adding_permissions()
 {
  var role=new RoleInfo{Grants=[new("contract.receipt.write",DataScope.Business)]};
  using var text=new UiText(null!,null!,new LanguageNotifications(),new InvoiceJs(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new InvoiceJs()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var html=await renderer.Dispatcher.InvokeAsync(async()=>System.Net.WebUtility.HtmlDecode((await renderer.RenderComponentAsync<PermissionGroups>(
   ParameterView.FromDictionary(new Dictionary<string,object?>{["Model"]=role}))).ToHtmlString()));
  Assert.Equal(4,html.Split("data-permission=\"settlement.").Length-1);
  Assert.Contains("部分授权",html);
  Assert.Contains("订单登记回款数据范围",html);
  Assert.Contains("合同登记回款数据范围",html);
  Assert.Equal(new Grant("contract.receipt.write",DataScope.Business),Assert.Single(role.Grants));
 }

 [PostgreSqlFact]
 public Task Unified_settlement_pages_and_proposals_distinguish_previous_amounts_from_the_current_entry()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var order=await SettlementOrder(f);
  await f.Sql.ExecuteAsync("UPDATE orders SET receipts_verified=false,invoices_verified=false WHERE id=@Id",new{order.Id});
  var user=new FixedUser(f.User);
  using var text=new UiText(null!,null!,new LanguageNotifications(),new InvoiceJs(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(new InvoiceJs())
   .AddSingleton(new ContractReceiptService(user,f.Db)).AddSingleton(new ContractInvoiceService(user,f.Db)).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  async Task<string> Render<T>(Dictionary<string,object?> args) where T:IComponent=>await renderer.Dispatcher.InvokeAsync(async()=>
   System.Net.WebUtility.HtmlDecode((await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(args))).ToHtmlString()));
  Dictionary<string,object?> args=new(){["Order"]=order,["Actor"]=await f.Workspace.MeAsync()};
  var receipts=await Render<ContractReceiptPanel>(args);
  var invoices=await Render<ContractInvoicePanel>(args);
  foreach(var (panel,tool,title,previous) in new[]{
   (receipts,"prepare_receipt","确认历史已收金额","不含本次到账"),
   (invoices,"prepare_invoice","确认历史已开票金额","不含本次开票")}){
   Assert.Contains(title,panel);
   Assert.Contains(previous,panel);
   Assert.Contains("填 0",panel);
   Assert.DoesNotContain("期初",panel);
   var probe=new HistoryProbe();
   probe.Plan(new HistoryRequest("get_order",new{id=order.Id}),new HistoryRequest(tool,new{orderId=order.Id,operation="opening",amount=0}));
   var agent=new AgentService(user,f.Db,new ProposalRequestModel(probe));
   var chat=await agent.CreateAsync();
   await agent.SendAsync(chat,Guid.NewGuid(),title+"为 0 元");
   var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
   var changes=probe.Results[1].GetProperty("preview").GetProperty("changes");
   Assert.Contains(changes.EnumerateArray(),x=>x.GetProperty("path").GetString()=="操作"&&x.GetProperty("after").GetString()==title);
   var card=await Render<AgentMaintenanceCard>(new(){["Proposal"]=proposal,["ShowControls"]=false});
   Assert.Contains(title,card);
   Assert.DoesNotContain("期初",card);
   await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  }
  var result=await new SalesService(user,f.Db).SettlementAsync(order.Id);
  Assert.Equal(0,result!.Received);
  Assert.Equal(0,result.Invoiced);
 });

 [PostgreSqlFact]
 public Task Unified_settlement_order_opening_and_new_payment_require_confirmation_without_a_contract()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f,"淘宝订单",50);
  await f.Sql.ExecuteAsync("UPDATE orders SET receipts_verified=false WHERE id=@Id",new{d.Id});
  var sales=new SalesService(new FixedUser(f.User),f.Db);
  object[] steps=[
   new{key="opening",tool="prepare_receipt",arguments=new{orderId=d.Id,operation="opening",amount=0},dependsOn=Array.Empty<string>()},
   new{key="payment",tool="prepare_receipt",arguments=new{orderId=d.Id,operation="record",amount=2500,method="银行转账",receivedDate=BusinessDate.Today},dependsOn=new[]{"opening"}}
  ];
  var plan=await PrepareSequence(f,("get_order",new{id=d.Id}),("prepare_operations",new{steps}));
  Assert.Null((await sales.SettlementAsync(d.Id))!.Received);
  await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
  var s=await sales.SettlementAsync(d.Id);
  Assert.Null(s!.ContractId);
  Assert.Equal(2500,s.Received);
  Assert.Equal(0,s.Invoiced);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts WHERE order_id=@Id",new{d.Id}));
 });

 [PostgreSqlFact]
 public Task Unified_settlement_order_reference_resolves_both_ledgers_to_the_observed_contract()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (d,c)=await SharedSettlement(f);
  object[] steps=[
   new{key="cash",tool="prepare_receipt",arguments=new{orderId=d.Id,operation="record",amount=20,receivedDate=BusinessDate.Today,method="现金"},dependsOn=Array.Empty<string>()},
   new{key="bill",tool="prepare_invoice",arguments=new{orderId=d.Id,operation="record",amount=50,issuedDate=BusinessDate.Today,invoiceNumber="003"},dependsOn=new[]{"cash"}}
  ];
  var plan=await PrepareSequence(f,("get_order",new{id=d.Id}),("prepare_operations",new{steps}));
  var batch=JsonSerializer.Deserialize<AgentOperationsPlan>(plan.Proposal.PayloadJson)!;
  Assert.All(batch.Steps,step=>Assert.Equal("contract",step.Proposal.Kind));
  await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
  var user=new FixedUser(f.User);
  var s=await new SalesService(user,f.Db).SettlementAsync(d.Id);
  Assert.Equal(c.Id,s!.ContractId);
  Assert.Equal(150,s.Received);
  Assert.Equal(450,s.Invoiced);
  Assert.Equal(2,(await new ContractInvoiceService(user,f.Db).GetAsync(c.Id))!.Records.Count);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contract_receipts WHERE order_id=@Id",new{d.Id}));
 });

 [PostgreSqlFact]
 public Task Unified_settlement_rejects_ambiguous_missing_and_wrong_document_ids()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  foreach(var tool in new[]{"prepare_receipt","prepare_invoice"}){
   foreach(var input in new object[]{new{operation="opening",amount=0},new{operation="opening",amount=0,orderId=d.Id,contractId=Guid.NewGuid()},
    new{operation="opening",amount=0,contractId=d.Id}}){
    var brain=new OperationSequenceBrain(("get_order",new{id=d.Id}),(tool,input));
    var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
    var chat=await agent.CreateAsync();
    await agent.SendAsync(chat,Guid.NewGuid(),"确认历史金额");
    Assert.Empty((await agent.GetAsync(chat)).Proposals);
   }
  }
 });

 [PostgreSqlFact]
 public Task Unified_settlement_pending_order_proposal_never_switches_owner_on_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  var plan=await PrepareSequence(f,("get_order",new{id=d.Id}),("prepare_receipt",new{orderId=d.Id,operation="record",amount=50,receivedDate=BusinessDate.Today,method="现金"}));
  var c=await SignSettlement(f,d,1000);
  await Assert.ThrowsAsync<RuleViolation>(()=>plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash));
  Assert.Empty((await new ContractReceiptService(new FixedUser(f.User),f.Db).GetAsync(c.Id))!.Records);
 });

 [PostgreSqlFact]
 public Task Unified_settlement_order_write_is_not_contract_write_after_signing()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (d,c)=await SharedSettlement(f);
  var peer=await GroupUser(f,"order-only",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),
    new("contract.view",DataScope.All),new("contract.amount.read",DataScope.All),new("order.receipt.write",DataScope.All)]);
  var probe=new HistoryProbe();
  probe.Plan(new HistoryRequest("get_order",new{id=d.Id}),new HistoryRequest("prepare_receipt",new{orderId=d.Id,operation="record",amount=30,receivedDate=BusinessDate.Today,method="现金"}));
  var agent=new AgentService(new FixedUser(peer.Id),f.Db,new ProposalRequestModel(probe));
  var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"准备登记订单回款");
  var actions=probe.Results[0].GetProperty("detail").GetProperty("settlement").GetProperty("actions");
  Assert.Equal("contract",actions.GetProperty("kind").GetString());
  Assert.False(actions.GetProperty("receipts").GetProperty("canWrite").GetBoolean());
  Assert.Empty((await agent.GetAsync(chat)).Proposals);
  Assert.Equal(130,(await new ContractService(new FixedUser(f.User),f.Db).GetAsync(c.Id)).Balance!.Received);
 });
}
