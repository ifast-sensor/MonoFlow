using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Document_authorization_matches_list_sql_for_all_four_document_types_and_scopes() => DbUpMigrationTests.InAgentDatabase(async cs =>
    {
        await using var f=await Setup(cs);
        var setup=await ShipmentSetup(f);var sales=new SalesService(new FixedUser(f.User),f.Db);
        var quoteInput=new QuoteDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};
        await sales.SaveQuoteAsync(quoteInput,Guid.NewGuid());var quote=await sales.QuoteAsync(quoteInput.Id);
        var contractInput=new ContractDraft{OrderId=setup.Order.Id,Title="权限回归",Terms="标准条款",Payments=[new(){Label="全款",Amount=setup.Order.Gross!.Value}]};
        var contracts=new ContractService(new FixedUser(f.User),f.Db);await contracts.SaveAsync(contractInput,Guid.NewGuid());
        var contract=await contracts.GetAsync(contractInput.Id);
        var draft=new ShipmentDraft{OrderId=setup.Order.Id,Recipient=setup.Order.Recipient,Phone=setup.Order.Phone,Address=setup.Order.ShippingAddress,Lines=[new(){OrderItemId=setup.Order.Lines[0].Id,Quantity=1}]};
        await new ShipmentService(new FixedUser(setup.User),f.Db).SaveAsync(draft,Guid.NewGuid());
        var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
        var directDraft=new ShipmentDraft{SourceKind="direct",Purpose="sample",CustomerId=quote.CustomerId,Recipient="现场",Address="现场地址",Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=1}]};
        await new ShipmentService(new FixedUser(f.User),f.Db).SaveAsync(directDraft,Guid.NewGuid());
        foreach(var target in new[]{("quotation",quote.Id),("order",setup.Order.Id),("contract",contract.Id)})
            await f.Sql.ExecuteAsync($"INSERT INTO document_participants(company_id,{target.Item1}_id,user_id) VALUES(@company,@id,@user)",new{company=quote.CompanyId,id=target.Item2,user=setup.User});
        await f.Db.RunAsync(async db=>
        {
            var order=(await db.OrderAsync(quote.CompanyId,setup.Order.Id,false))!;
            var q=(await db.QuoteAsync(quote.CompanyId,quote.Id,amounts:false))!;
            var c=(await db.ContractAsync(quote.CompanyId,contract.Id,amounts:false))!;
            var shipment=(await db.ShipmentAsync(quote.CompanyId,draft.Id))!;
            foreach(var kind in new[]{"quotation","order","contract","shipment"})
            {
                var authorization=kind switch{"order"=>ResourceAuthorization.For(kind,order.Access),"quotation"=>ResourceAuthorization.For(kind,q.Access),"contract"=>ResourceAuthorization.For(c),_=>ResourceAuthorization.For(shipment)};
                var expectedId=kind switch{"order"=>order.Id,"quotation"=>q.Id,"contract"=>c.Id,_=>shipment.Id};
                async Task<bool> Listed(Actor actor) => kind switch
                {
                    "quotation" or "order" => (await db.SalesPageAsync(actor,new(),kind=="order")).Items.Any(x=>x.Id==expectedId),
                    "contract" => (await db.ContractPageAsync(actor,new())).Items.Any(x=>x.Id==expectedId),
                    _ => (await db.ShipmentPageAsync([actor],new())).Items.Any(x=>x.Id==expectedId)
                };
                foreach(var scope in PermissionCatalog.AllowedScopes(kind+".view"))
                foreach(var user in new[]{f.User,setup.User,Guid.NewGuid()})
                {
                    var actor=new Actor(user,quote.CompanyId,"检查",true,[new(kind+".view",scope),..(kind=="shipment"?new[]{new Grant("order.view",DataScope.All)}:[])]);
                    Assert.Equal(authorization.Can(actor,kind+".view"),await Listed(actor));
                    Assert.False(await Listed(actor with{Active=false}));
                    Assert.False(await Listed(actor with{CompanyId=Guid.NewGuid()}));
                }
            }
            // 直接发货不要求订单查看权限；订单发货则要求来源订单可见。
            var warehouse=new Actor(setup.User,quote.CompanyId,"仓管",true,[new("shipment.view",DataScope.All)]);
            var direct=(await db.ShipmentAsync(quote.CompanyId,directDraft.Id))!;
            var ordered=(await db.ShipmentAsync(quote.CompanyId,draft.Id))!;
            Assert.True(ResourceAuthorization.For(direct).Can(warehouse,"shipment.view"));
            Assert.False(ResourceAuthorization.For(ordered).Can(warehouse,"shipment.view"));
            var warehousePage=await db.ShipmentPageAsync([warehouse],new(){PageSize=100});
            Assert.Contains(warehousePage.Items,x=>x.Id==direct.Id);
            Assert.DoesNotContain(warehousePage.Items,x=>x.Id==ordered.Id);
            var all=new Actor(f.User,quote.CompanyId,"检查",true,[new("shipment.view",DataScope.All),new("order.view",DataScope.All)]);
            Assert.Empty((await db.ShipmentPageAsync([all,all with{CompanyId=Guid.NewGuid()}],new())).Items);
            Assert.Empty((await db.ShipmentPageAsync([all,all with{Active=false}],new())).Items);
            return true;
        });
    });
}
