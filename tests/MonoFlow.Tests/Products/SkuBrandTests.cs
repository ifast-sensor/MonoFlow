using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web;
using MonoFlow.Web.Components.Products;
using MonoFlow.Web.Components.Shared;
using Xunit;

namespace MonoFlow.Tests;

public sealed class SkuBrandTests
{
    [PostgreSqlFact]
    public Task Sku_brand_inherits_product_brand_and_can_override_per_sku() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await RemainingRolloutTests.Fixture.Create(cs);
        var ws = f.Workspace;
        var own = new ProductBrand { Name = "自有品牌" };
        var oem = new ProductBrand { Name = "代工品牌" };
        await ws.SaveProductBrandAsync(own);
        await ws.SaveProductBrandAsync(oem);
        var product = await ws.ProductAsync(f.Product.Id);
        product.BrandId = own.Id;
        await ws.SaveProductAsync(product);

        var inherited = Assert.Single(await ws.SpecificationsAsync(f.Product.Id));
        Assert.Null(inherited.BrandId);
        Assert.Equal("自有品牌", inherited.Brand);

        var overridden = new ProductSpecification { ProductId = f.Product.Id, Code = "SKU-OEM", Name = "代工规格", BrandId = oem.Id };
        await ws.SaveSpecificationsAsync(f.Product.Id, (await ws.ProductAsync(f.Product.Id)).Version, [overridden]);
        var saved = (await ws.SpecificationsAsync(f.Product.Id)).Single(s => s.Code == "SKU-OEM");
        Assert.Equal(oem.Id, saved.BrandId);
        Assert.Equal("代工品牌", saved.Brand);

        var page = await ws.ProductPageAsync(new() { Search = f.Product.Code });
        var listBrand = Assert.Single(page.Items).Brand;
        Assert.Contains("自有品牌", listBrand);
        Assert.Contains("代工品牌", listBrand);
        var skuPage = await ws.SalesSkuPageAsync(new() { Code = "SKU-OEM", Status = "all" });
        Assert.Equal("代工品牌", Assert.Single(skuPage.Items).Brand);
        var byBrand = await ws.ProductPageAsync(new() { Search = "代工品牌" });
        Assert.Contains(byBrand.Items, p => p.Id == f.Product.Id);
    });

    [PostgreSqlFact]
    public Task Sku_brand_rejects_unknown_and_newly_disabled_brands() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await RemainingRolloutTests.Fixture.Create(cs);
        var ws = f.Workspace;
        var disabled = new ProductBrand { Name = "停用品牌" };
        await ws.SaveProductBrandAsync(disabled);
        disabled = (await ws.ProductBrandsAsync()).Single(b => b.Id == disabled.Id);
        disabled.Active = false;
        await ws.SaveProductBrandAsync(disabled);
        var version = (await ws.ProductAsync(f.Product.Id)).Version;
        await Assert.ThrowsAsync<RuleViolation>(() => ws.SaveSpecificationsAsync(f.Product.Id, version, [new() { ProductId = f.Product.Id, Code = "SKU-DISABLED", Name = "停用品牌规格", BrandId = disabled.Id }]));
        await Assert.ThrowsAsync<RuleViolation>(() => ws.SaveSpecificationsAsync(f.Product.Id, version, [new() { ProductId = f.Product.Id, Code = "SKU-UNKNOWN", Name = "未知品牌规格", BrandId = Guid.NewGuid() }]));
        Assert.Single(await ws.SpecificationsAsync(f.Product.Id));
    });

    [PostgreSqlFact]
    public Task Quotation_line_snapshot_uses_the_selected_sku_brand() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await RemainingRolloutTests.Fixture.Create(cs);
        var ws = f.Workspace;
        var brand = new ProductBrand { Name = "SKU 品牌" };
        await ws.SaveProductBrandAsync(brand);
        await ws.SaveSpecificationsAsync(f.Product.Id, (await ws.ProductAsync(f.Product.Id)).Version,
            [new() { ProductId = f.Product.Id, Code = "SKU-BRAND", Name = "品牌规格", BrandId = brand.Id, Prices = [new() { Minimum = 1, UnitPrice = 100 }] }]);
        var sku = (await ws.SpecificationsAsync(f.Product.Id)).Single(s => s.Code == "SKU-BRAND");
        var draft = new QuoteDraft
        {
            CustomerId = f.Customer.Id,
            Lines = [new() { ProductId = f.Product.Id, SpecificationId = sku.Id, SpecificationVersion = sku.Version, Quantity = 1, UnitPrice = 100 }]
        };
        await f.Sales.SaveQuoteAsync(draft, Guid.NewGuid());
        var quote = await f.Sales.QuoteAsync(draft.Id);
        Assert.Equal("SKU 品牌", quote.Lines.Single().Brand);
    });

    [PostgreSqlFact]
    public Task Direct_shipment_uses_the_selected_sku_brand() => DbUpMigrationTests.InDatabase(async cs =>
    {
        await using var f = await RemainingRolloutTests.Fixture.Create(cs);
        var ws = f.Workspace;
        var brand = new ProductBrand { Name = "发货品牌" };
        await ws.SaveProductBrandAsync(brand);
        await ws.SaveSpecificationsAsync(f.Product.Id, (await ws.ProductAsync(f.Product.Id)).Version,
            [new() { ProductId = f.Product.Id, Code = "SKU-SHIP", Name = "发货规格", BrandId = brand.Id }]);
        var sku = (await ws.SpecificationsAsync(f.Product.Id)).Single(s => s.Code == "SKU-SHIP");
        var draft = new ShipmentDraft
        {
            SourceKind = "direct",
            CustomerId = f.Customer.Id,
            Purpose = "sale",
            Recipient = "收货人",
            Address = "地址",
            Lines = [new() { ProductId = f.Product.Id, SpecificationId = sku.Id, Quantity = 1 }]
        };
        var ships = new ShipmentService(f.User, f.Db);
        await ships.SaveAsync(draft, Guid.NewGuid());
        Assert.Equal("发货品牌", (await ships.GetAsync(draft.Id)).Lines.Single().Brand);
    });

    [Fact]
    public void Sales_picker_carries_the_sku_brand()
    {
        var item = PickerItem.From(new SalesSku { Code = "SKU", Name = "规格", Brand = "品牌" });
        Assert.Equal("品牌", item.Brand);
    }

    [Fact]
    public async Task Brand_select_renders_the_default_label_and_follow_option()
    {
        var js = new Js();
        using var text = new UiText(null!, null!, new LanguageNotifications(), js, NullLogger<UiText>.Instance);
        await using var services = new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton<IJSRuntime>(js).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, NullLoggerFactory.Instance);
        var item = new ProductBrand { Id = Guid.NewGuid(), Name = "OEM", Active = true };
        var html = await renderer.Dispatcher.InvokeAsync(async () => WebUtility.HtmlDecode((await renderer.RenderComponentAsync<ProductBrandSelect>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Items"] = new[] { item },
            ["Value"] = (Guid?)null,
            ["Label"] = "默认厂商／品牌",
            ["EmptyLabel"] = "跟随型号：自有品牌"
        }))).ToHtmlString()));
        Assert.Contains("默认厂商／品牌", html);
        Assert.Contains("跟随型号：自有品牌", html);
        Assert.Contains("OEM", html);
    }

    sealed class Js : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string name, object?[]? args) => ValueTask.FromResult(default(T)!);
        public ValueTask<T> InvokeAsync<T>(string name, CancellationToken token, object?[]? args) => InvokeAsync<T>(name, args);
    }
}