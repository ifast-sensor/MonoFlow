using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class SalesService
{
    public Task<QuoteLineInput> NewSkuLineAsync(Guid product,Guid specification,long version)=>Read<QuoteLineInput>(async(db,a)=>{
        a.Require("product.view");a.Require("product.price.read");
        var p=await db.ProductAsync(a.CompanyId,product,false)??throw new RuleViolation("产品不存在。");
        var s=(await db.ProductSpecificationsAsync(a.CompanyId,product,true)).SingleOrDefault(x=>x.Id==specification&&x.Active)??throw new RuleViolation("SKU 已停用或删除，请重新选择。");
        if(!p.Active)throw new RuleViolation("产品已停用。");BusinessExecutor.Version(s.Version,version);
        var tier=TierPricing.Find(s.Prices??[],1);
        return new(){TaxRate=tier?.TaxRate??ProductKinds.DefaultTaxRate(p.Kind),GrossUnitPrice=tier?.GrossUnitPrice,ProductId=product,Unit=p.Unit,Kind=p.Kind,SpecificationId=s.Id,SpecificationVersion=s.Version,UnitPrice=tier?.NetUnitPrice??0};
    });
    internal static async Task<(string Snapshot,decimal? Price,long Revision,string Source,decimal Minimum,ProductSpecification? Sku,PriceTier? Tier)> ResolveSpecification(IWorkspace db,Actor a,Product product,QuoteLineInput input,SalesLine? previous=null)
    {
        var saved=LineSpecification.Read(previous?.SpecificationJson);
        var selectedId=input.SpecificationId;var selectedVersion=input.SpecificationVersion;
        if(selectedId is null && input.CustomSpecifications is null && previous is null){var fallback=(await db.ProductSpecificationsAsync(a.CompanyId,product.Id,true)).SingleOrDefault(s=>s.IsDefault&&s.Active);selectedId=fallback?.Id;selectedVersion=fallback?.Version;}
        // Older clients omitting spec fields keep the saved snapshot when updating a line.
        if(selectedId is null && input.CustomSpecifications is null && saved.SpecificationId is not null){selectedId=saved.SpecificationId;selectedVersion=saved.Version;}
        if(selectedId is Guid id){
            var keep=saved.SpecificationId==id&&saved.Version==selectedVersion;
            var s=(await db.ProductSpecificationsAsync(a.CompanyId,product.Id,true)).SingleOrDefault(s=>s.Id==id);
            // A saved line owns its snapshot. Retirement only prevents new selection;
            // changed commercial terms still pass the usual manual-price review.
            if(keep && (s is null||!s.Active))return(JsonSerializer.Serialize(saved.WithCustomization(input.CustomSpecifications)),null,previous!.PriceRevision??0,"manual",previous.TierMinimum??1,s,null);
            if(s is null)throw new RuleViolation("标准规格不属于当前型号或已删除。");
            if(!s.Active)throw new RuleViolation("标准规格已停用，请选择其他规格。");
            if(!keep && s.Version!=selectedVersion)throw new RuleViolation("标准规格已更新，请重新选择并核对。");
            var snapshot=(keep?saved:LineSpecification.FromSku(s)).WithCustomization(input.CustomSpecifications);
            if(input.CustomSpecifications is not null)return(JsonSerializer.Serialize(snapshot),null,0,"manual",1,s,null);
            var tier=TierPricing.Find(s.Prices??[],input.Quantity);
            return(JsonSerializer.Serialize(snapshot),tier?.NetUnitPrice,s.PriceVersion,"sku",tier?.Minimum??1,s,tier);
        }
        if(input.SpecificationVersion is not null)throw new RuleViolation("未选择标准规格时不能指定规格版本。");
        if(input.CustomSpecifications is not null){return(JsonSerializer.Serialize(new LineSpecification().WithCustomization(input.CustomSpecifications)),null,0,"manual",1,null,null);}
        var fallbackTier=TierPricing.Find(product.DefaultSkuPrices??[],input.Quantity);
        return(previous?.SpecificationJson??"{}",fallbackTier?.NetUnitPrice,product.DefaultSkuPriceVersion,"sku",fallbackTier?.Minimum??1,null,fallbackTier);
    }
    public Task<PriceSuggestion> SuggestSpecificationAsync(Guid product,Guid specification,decimal quantity)=>Read<PriceSuggestion>(async(db,a)=>{
        a.Require("product.view");a.Require("product.price.read");var p=await db.ProductAsync(a.CompanyId,product,true)??throw new RuleViolation("型号不存在。");
        var s=(await db.ProductSpecificationsAsync(a.CompanyId,product,true)).SingleOrDefault(x=>x.Id==specification&&x.Active)??throw new RuleViolation("标准规格不存在或已停用。");
        if(!p.Active)throw new RuleViolation("型号已停用。");var price=TierPricing.Match(s.Prices??[],quantity);var tier=TierPricing.Find(s.Prices??[],quantity)!;return new(p.Id,p.Code,p.Name,p.Unit,quantity,price,s.PriceVersion,tier.Minimum){GrossUnitPrice=tier.GrossUnitPrice,TaxRate=tier.TaxRate};
    });
    internal static async Task<PriceTier> ResolveSystemPrice(IWorkspace db,Actor a,Product p,QuoteLineInput line)
    {
        var specification=await ResolveSpecification(db,a,p,line);
        if(line.CustomSpecifications is not null)throw new RuleViolation("定制规格需要明确本次成交单价。","needs_input");
        return specification.Tier??throw new RuleViolation("该数量没有适用价格，请询价或填写本次成交单价。","needs_input");
    }
}
