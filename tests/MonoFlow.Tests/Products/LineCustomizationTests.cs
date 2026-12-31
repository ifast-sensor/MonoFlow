using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    static List<SpecificationValue> CustomLength(decimal length)=>[new(){Name="长度",Number=length,Unit="m"}];

    [Fact] public void Line_customization_preserves_base_and_legacy_snapshots()
    {
        var sku=Cable(Guid.NewGuid());var basis=LineSpecification.FromSku(sku);
        var custom=basis.WithCustomization(CustomLength(8));
        Assert.Equal(sku.Id,custom.SpecificationId);Assert.Equal(8,custom.Values[0].Number);
        Assert.Equal("A/B",custom.Values[1].Text);Assert.Single(custom.CustomSpecifications!);
        Assert.Equal(5,basis.Values[0].Number);Assert.Equal(5,sku.Values[0].Number);
        var saved=LineSpecification.Read(JsonSerializer.Serialize(custom));
        Assert.Equal(12,saved.WithCustomization(CustomLength(12)).Values[0].Number);
        Assert.Equal(5,saved.WithCustomization(null).Values[0].Number);
        Assert.Equal("standard",saved.WithCustomization(null).Kind);
        Assert.DoesNotContain("5 m",custom.Summary);Assert.Contains("本单定制",custom.Summary);
        var legacy=LineSpecification.Read("{\"Kind\":\"custom\",\"Values\":[{\"Name\":\"长度\",\"Number\":3.5,\"Unit\":\"m\"}]}");
        Assert.Equal(3.5m,Assert.Single(QuoteLineInput.From(new(){SpecificationJson=JsonSerializer.Serialize(legacy)}).CustomSpecifications!).Number);
        Assert.False(custom.SameConfiguration(basis));
        Assert.True(custom.SameConfiguration(basis.WithCustomization([new(){Name="长度",Number=8,Unit="m"}])));
    }

    [PostgreSqlFact] public Task Line_customization_edits_keep_frozen_base_and_can_restore_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var sku=Cable(product.Id);
        await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,[sku]);sku=(await f.Workspace.SpecificationsAsync(product.Id)).Single(s=>s.Id==sku.Id);
        var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=SkuOrder(f,sku);draft.DiscountReason="定制成交价";draft.Lines[0].CustomSpecifications=CustomLength(8);
        await sales.SaveOrderDraftAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);var snapshot=order.Lines[0].SpecificationJson;
        Assert.Equal("manual",order.Lines[0].PriceSource);
        product=await f.Workspace.ProductAsync(product.Id);sku.Values=[new(){Name="长度",Number=20,Unit="m"},new(){Name="接插件",Text="C/D"}];await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,[sku]);
        draft=(OrderDraft)SalesService.Draft(order,"order");draft.Terms="保留已定规格";await sales.SaveOrderDraftAsync(draft,Guid.NewGuid());order=await sales.OrderAsync(order.Id);
        Assert.Equal(snapshot,order.Lines[0].SpecificationJson);
        draft=(OrderDraft)SalesService.Draft(order,"order");draft.Lines[0].CustomSpecifications=CustomLength(12);await sales.SaveOrderDraftAsync(draft,Guid.NewGuid());order=await sales.OrderAsync(order.Id);
        Assert.Equal("A/B",LineSpecification.Read(order.Lines[0].SpecificationJson).Values[1].Text);
        draft=(OrderDraft)SalesService.Draft(order,"order");draft.Lines[0].CustomSpecifications=null;await sales.SaveOrderDraftAsync(draft,Guid.NewGuid());
        Assert.Equal(5,LineSpecification.Read((await sales.OrderAsync(order.Id)).Lines[0].SpecificationJson).Values[0].Number);
    });

    [PostgreSqlFact] public Task Line_customization_agent_uses_base_sku_and_requires_agreed_price()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var sku=Cable(product.Id);await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,[sku]);
        var prepared=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search=sku.Code,page=1,includePrices=true}),
            ("prepare_order",new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="定制成交价",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku.Code,quantity=2,unitPrice=60,discountPercent=0,taxRate=0,customSpecifications=new[]{new{name="长度",number=8,text=(string?)null,unit="m"}}}}}));
        var id=await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);
        var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(id);var snapshot=LineSpecification.Read(order.Lines[0].SpecificationJson);
        Assert.Equal(sku.Id,snapshot.SpecificationId);Assert.Equal(8,snapshot.Values[0].Number);Assert.Equal("A/B",snapshot.Values[1].Text);Assert.Equal(2,order.Lines[0].Quantity);
        await f.Db.RunAsync(async db=>{
            var actor=await db.ActorAsync(f.User);var p=await db.ProductAsync(actor.CompanyId,f.Product,true);var line=QuoteLineInput.From(order.Lines[0]);
            var error=await Assert.ThrowsAsync<RuleViolation>(()=>SalesService.ResolveSystemPrice(db,actor,p!,line));Assert.Contains("成交单价",error.Message);return true;
        });
    });

    [PostgreSqlFact] public Task Line_customization_direct_shipment_tools_keep_distinct_lengths_and_print_them()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var sku=Cable(product.Id);await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,[sku]);
        var prepared=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search=sku.Code,page=1,includePrices=false}),
            ("prepare_shipment",new{sourceKind="direct",customerId=f.Customer,purpose="sample",date=BusinessDate.Today,recipient="张工",address="现场",lines=new[]{8,12}.Select(n=>new{productId=f.Product,specificationId=sku.Id,quantity=2,customSpecifications=new[]{new{name="长度",number=n,text=(string?)null,unit="m"}}}).ToArray()}));
        var id=await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);var ships=new ShipmentService(new FixedUser(f.User),f.Db);var s=await ships.GetAsync(id);
        Assert.Equal(2,s.Lines.Count);Assert.All(s.Lines,l=>Assert.Equal("A/B",LineSpecification.Read(l.SpecificationJson).Values[1].Text));
        var brain=new OperationSequenceBrain(("get_shipment",new{id}),("search_sales_skus",new{search=sku.Code,page=1,includePrices=false}),
            ("prepare_shipment_update",new{shipmentId=id,changes=new{lines=s.Lines.Select(l=>new{id=l.Id,quantity=3}).ToArray()}}));
        var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"本批每行改为3根");var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,brain.Feedback);var proposal=Assert.Single(view.Proposals);
        await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var changed=await ships.GetAsync(id);
        Assert.Equal(s.Lines.Select(l=>l.SpecificationJson),changed.Lines.Select(l=>l.SpecificationJson));Assert.All(changed.Lines,l=>Assert.Equal(3,l.Quantity));
        var duplicate=ShipmentService.Draft(changed);duplicate.Lines[1].CustomSpecifications=CustomLength(8);Assert.Contains("合并数量",(await Assert.ThrowsAsync<RuleViolation>(()=>ships.SaveAsync(duplicate,Guid.NewGuid()))).Message);
        await f.Db.RunAsync(async db=>{var print=await DocumentPrintService.Source(db,await db.ActorAsync(f.User),new("shipment",id));Assert.Contains("8 m",print.Data.Items[0]["item.specification"]);Assert.Contains("12 m",print.Data.Items[1]["item.name"]);Assert.Equal("3",print.Data.Items[0]["item.quantity"]);return true;});
        var reset=ShipmentService.Draft(changed);reset.Lines[0].CustomSpecifications=null;
        await f.Db.RunAsync(async db=>{var preview=await ShipmentService.PrepareAgentUpdateAsync(db,await db.ActorAsync(f.User),reset);Assert.True(preview.Lines[0].SpecificationChanged);Assert.True(preview.Lines[0].Changed);Assert.False(preview.Lines[1].Changed);Assert.Equal(changed.Lines[0].SpecificationJson,preview.Lines[0].BeforeSpecificationJson);return true;});
        await ships.SaveAsync(reset,Guid.NewGuid());Assert.Equal(5,LineSpecification.Read((await ships.GetAsync(id)).Lines[0].SpecificationJson).Values[0].Number);
    });

    [PostgreSqlFact] public Task Line_customization_prevents_linking_different_lengths_to_order()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);var sales=new SalesService(new FixedUser(f.User),f.Db);var ships=new ShipmentService(new FixedUser(f.User),f.Db);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
        var draft=new OrderDraft{CustomerId=f.Customer,DiscountReason="定制价",Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,SpecificationVersion=sku.Version,Quantity=2,UnitPrice=100,CustomSpecifications=CustomLength(8)}]};
        await sales.SaveOrderDraftAsync(draft,Guid.NewGuid());var order=await sales.OrderAsync(draft.Id);if(order.NeedsReview){await sales.ReviewOrderAsync(new(order.Id,order.Version,Guid.NewGuid(),"同意"));order=await sales.OrderAsync(order.Id);}await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
        var direct=new ShipmentDraft{SourceKind="direct",Purpose="sale",CustomerId=f.Customer,Recipient="张工",Address="现场",Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=1,CustomSpecifications=CustomLength(12)}]};
        await ships.SaveAsync(direct,Guid.NewGuid());var s=await ships.GetAsync(direct.Id);await ships.ActAsync(new(s.Id,s.Version,Guid.NewGuid(),BusinessDate.Today),"post");s=await ships.GetAsync(s.Id);
        var error=await Assert.ThrowsAsync<RuleViolation>(()=>ships.LinkOrderAsync(new(s.Id,s.Version,order.Id,order.Version,new(){{s.Lines[0].Id,order.Lines[0].Id}},"后补订单",Guid.NewGuid())));Assert.Contains("交付规格",error.Message);
        var inherited=new ShipmentDraft{OrderId=order.Id,Recipient="张工",Address="现场",AddressReason="指定现场",Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=1,CustomSpecifications=CustomLength(12)}]};Assert.Contains("沿用来源规格",(await Assert.ThrowsAsync<RuleViolation>(()=>ships.SaveAsync(inherited,Guid.NewGuid()))).Message);
    });
}
