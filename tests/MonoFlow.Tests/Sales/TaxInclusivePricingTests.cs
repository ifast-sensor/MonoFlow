using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class TaxInclusivePricingTests
{
    [Fact] public void Inclusive_catalog_display_preserves_exact_gross_and_does_not_fill_missing_historical_tax()
    {
        var tier=new PriceTier{UnitPrice=176.99115m,GrossUnitPrice=200,TaxRate=13};
        var before=JsonSerializer.Serialize(tier);Assert.Equal(200m,tier.InclusiveUnitPrice);Assert.Equal(before,JsonSerializer.Serialize(tier));
        tier.GrossUnitPrice=null;Assert.Equal(199.9999995m,176.99115m*1.13m);Assert.Equal(200m,tier.InclusiveUnitPrice);
        tier.TaxRate=null;Assert.Null(tier.InclusiveUnitPrice);Assert.Equal(176.99115m,tier.UnitPrice);
        tier.UnitPrice=100;tier.TaxRate=6;Assert.Equal(106m,tier.InclusiveUnitPrice);
    }
    [PostgreSqlFact] public Task Upgrade_keeps_historical_net_prices_and_amounts_and_is_repeatable()=>DbUpMigrationTests.InPreviousDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        var draft=f.Quote();draft.Lines[0].TaxRate=13;await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());var before=await f.Sales.QuoteAsync(draft.Id);
        // Restore just the previous schema boundary, retaining a real historical net-price document.
        await f.Sql.ExecuteAsync("""
            ALTER TABLE quotation_versions DROP COLUMN price_basis;
            ALTER TABLE orders DROP COLUMN price_basis;
            ALTER TABLE quotation_items DROP COLUMN gross_unit_price;
            ALTER TABLE order_items DROP COLUMN gross_unit_price;
            ALTER TABLE contract_version_items DROP COLUMN gross_unit_price;
            DELETE FROM schemaversions WHERE scriptname='MonoFlow.Infrastructure.Migrations.20261030_001_commercial_price_basis.sql';
            """);
        await f.Db.MigrateAsync();await f.Db.MigrateAsync();var after=await f.Sales.QuoteAsync(draft.Id);
        Assert.Equal(PricingCalculator.Exclusive,after.PriceBasis);Assert.Null(after.Lines[0].GrossUnitPrice);
        Assert.Equal(before.Version,after.Version);Assert.Equal(before.Lines[0].UnitPrice,after.Lines[0].UnitPrice);
        Assert.Equal(before.Net,after.Net);Assert.Equal(before.Tax,after.Tax);Assert.Equal(before.Gross,after.Gross);
    });
    [Theory][InlineData(0)][InlineData(6)][InlineData(13)][InlineData(100)]
    public void Inclusive_original_price_drives_amounts_without_reverse_conversion_drift(decimal rate)
    {
        var line=new SalesLine{Unit="台",Quantity=1000000,GrossUnitPrice=100,UnitPrice=0,TaxRate=rate,DiscountPercent=0};
        var totals=PricingCalculator.Calculate([line],null);
        Assert.Equal(100000000m,totals.Gross);Assert.Equal(totals.Gross,totals.Net+totals.Tax);
        Assert.Equal(100m,line.InclusiveUnitPrice);Assert.Equal(PricingCalculator.NetUnitPrice(100,rate),line.UnitPrice);
        var discounted=PricingCalculator.Calculate([line],99999999.99m);
        Assert.Equal(99999999.99m,discounted.Gross);Assert.Equal(discounted.Gross,discounted.Net+discounted.Tax);Assert.Equal(100m,line.GrossUnitPrice);
    }
    [Fact] public void Switching_display_preserves_input_and_tax_changes_follow_the_selected_basis()
    {
        var line=new QuoteLineInput{TaxRate=13};line.SetPrice(PricingCalculator.Inclusive,100);
        Assert.Equal(88.495575m,line.PriceFor(PricingCalculator.Exclusive));Assert.Equal(100m,line.PriceFor(PricingCalculator.Inclusive));
        line.SetTaxRate(PricingCalculator.Inclusive,6);Assert.Equal(100m,line.GrossUnitPrice);Assert.Equal(94.339623m,line.UnitPrice);
        line.SetTaxRate(PricingCalculator.Exclusive,13);Assert.Null(line.GrossUnitPrice);Assert.Equal(94.339623m,line.UnitPrice);
        var draft=new OrderDraft{PriceBasis=PricingCalculator.Inclusive,Lines=[line]};
        Assert.Equal(PricingCalculator.Inclusive,JsonSerializer.Deserialize<OrderDraft>(JsonSerializer.Serialize(draft))!.PriceBasis);
        Assert.Equal(PricingCalculator.Exclusive,JsonSerializer.Deserialize<OrderDraft>("{}")!.PriceBasis);
    }
    [Fact] public void Unknown_tax_is_not_zero_and_invalid_gross_prices_are_rejected()
    {
        var input=new QuoteLineInput{TaxRate=null};input.SetPrice(PricingCalculator.Inclusive,100);Assert.Null(input.TaxRate);
        Assert.Null(input.PriceFor(PricingCalculator.Exclusive));
        Assert.Throws<RuleViolation>(()=>PricingCalculator.Calculate([new(){Unit="台",UnitPrice=input.UnitPrice,GrossUnitPrice=input.GrossUnitPrice,TaxRate=null,DiscountPercent=0}],null));
        input.SetTaxRate(PricingCalculator.Exclusive,13);Assert.Equal(88.495575m,input.UnitPrice);Assert.Null(input.GrossUnitPrice);
        Assert.Throws<RuleViolation>(()=>PricingCalculator.NetUnitPrice(-1,13));
        Assert.Throws<RuleViolation>(()=>PricingCalculator.NetUnitPrice(100.0000001m,13));
        Assert.Throws<RuleViolation>(()=>PricingCalculator.NetUnitPrice(100,13.001m));
    }
    [Theory][InlineData("docx")][InlineData("xlsx")]
    public void Gross_price_templates_use_the_same_required_field_alternative(string format)
    {
        var entries=TemplateIntakeTests.Entries("quotation",format).Select(e=>(e.Name,e.Text.Replace("item.unit_price","item.gross_unit_price"))).ToList();
        var bytes=TemplateIntakeTests.Zip(entries);var inspector=new OfficeTemplateInspector();var structure=inspector.Inspect("quote."+format,bytes);
        var mapping=TemplateIntakeTests.GoodMapping("quotation",structure);mapping.Validate("quotation",structure,true);
        var sample=TemplateTrialData.Samples("quotation")[0];
        var output=inspector.Inspect("filled."+format,new OfficeTemplateRenderer().Render(format,"quotation",bytes,mapping,sample));
        Assert.Contains(output.Nodes,n=>n.Text=="113.00");Assert.DoesNotContain(output.Nodes,n=>n.Text=="100.00");
    }
    [PostgreSqlFact] public Task Inclusive_quotes_copy_revise_convert_and_freeze_in_contracts()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        var quote=new QuoteDraft{CustomerId=f.Customer.Id,PriceBasis=PricingCalculator.Inclusive,DiscountReason="含税成交价",Lines=[new(){ProductId=f.Product.Id,Quantity=3,GrossUnitPrice=100,TaxRate=13}]};
        var saveKey=Guid.NewGuid();await f.Sales.SaveQuoteAsync(quote,saveKey);await f.Sales.SaveQuoteAsync(quote,saveKey);Assert.Equal(0m,quote.Lines[0].UnitPrice);var q=await f.Sales.QuoteAsync(quote.Id);
        Assert.Equal(300m,q.Gross);Assert.Equal(265.49m,q.Net);Assert.Equal(100m,q.Lines[0].GrossUnitPrice);
        var copied=await f.Sales.CopyAsync(new("quotation",q.Id,q.Version,Guid.NewGuid()));var copy=await f.Sales.QuoteAsync(copied);
        Assert.Equal(q.PriceBasis,copy.PriceBasis);Assert.Equal(q.Gross,copy.Gross);Assert.Equal(100m,copy.Lines[0].GrossUnitPrice);
        await f.Sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid(),"确认含税价"),"review");q=await f.Sales.QuoteAsync(q.Id);
        await f.Sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue");q=await f.Sales.QuoteAsync(q.Id);
        await f.Sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid(),"客户确认"),"accept");q=await f.Sales.QuoteAsync(q.Id);
        var orderId=await f.Sales.ConvertAsync(new(q.Id,q.Version,Guid.NewGuid(),BusinessDate.Today,null));var order=await f.Sales.OrderAsync(orderId);
        Assert.Equal(PricingCalculator.Inclusive,order.PriceBasis);Assert.Equal(q.Gross,order.Gross);Assert.Equal(100m,order.Lines[0].GrossUnitPrice);
        var orderCopy=await f.Sales.CopyAsync(new("order",order.Id,order.Version,Guid.NewGuid()));Assert.Equal(300m,(await f.Sales.OrderAsync(orderCopy)).Gross);
        var source=await f.Db.RunAsync(async db=>await DocumentPrintService.Source(db,await db.ActorAsync(await f.User.GetIdAsync()),new("quotation",q.Id,q.Revision)));
        Assert.Equal("100.00",source.Data.Items[0]["item.gross_unit_price"]);Assert.Equal("88.495575",source.Data.Items[0]["item.unit_price"]);Assert.Equal("300.00",source.Data.Items[0]["item.line_total"]);
        q=await f.Sales.QuoteAsync(q.Id);await f.Sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"revise");var revised=await f.Sales.QuoteAsync(q.Id);
        Assert.Equal(q.Revision+1,revised.Revision);Assert.Equal(PricingCalculator.Inclusive,revised.PriceBasis);Assert.Equal(100m,revised.Lines[0].GrossUnitPrice);Assert.Equal(300m,revised.Gross);
        await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await f.Sales.OrderAsync(order.Id);
        var contracts=new ContractService(f.User,f.Db);var contract=new ContractDraft{OrderId=order.Id,Title="含税成交合同",Amount=300,Payments=[new(){Label="合同款",Amount=300}]};
        await contracts.SaveAsync(contract,Guid.NewGuid());var c=await contracts.GetAsync(contract.Id);
        Assert.Equal(100m,c.Lines[0].GrossUnitPrice);Assert.Equal(300m,c.Lines[0].Gross);
        await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(await f.User.GetIdAsync());var hidden=(await db.OrderAsync(actor.CompanyId,order.Id,false))!;Assert.Null(hidden.Lines[0].GrossUnitPrice);Assert.Null(hidden.Lines[0].InclusiveUnitPrice);var hiddenContract=(await db.ContractAsync(actor.CompanyId,c.Id,null,false))!;Assert.Null(hiddenContract.Lines[0].GrossUnitPrice);return true;});
    });
}
