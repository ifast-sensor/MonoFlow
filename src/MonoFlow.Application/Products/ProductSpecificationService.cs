using MonoFlow.Domain;
namespace MonoFlow.Application;
public partial interface IWorkspace
{
    Task<IReadOnlyList<ProductSpecification>> ProductSpecificationsAsync(Guid company,Guid product,bool prices);
    Task<PageResult<ProductSpecification>> ProductSpecificationsPageAsync(Guid company,Guid product,bool prices,ListQuery query);
    Task DeleteProductSpecificationAsync(Actor actor,Guid product,long productVersion,Guid specification,long specificationVersion);
    Task SaveProductSpecificationsAsync(Actor actor,Guid product,long version,IReadOnlyList<ProductSpecification> specifications);
}
public sealed partial class WorkspaceService
{
    public Task<IReadOnlyList<ProductSpecification>> SpecificationsAsync(Guid product)=>Run((db,a)=>{a.Require("product.view");return db.ProductSpecificationsAsync(a.CompanyId,product,a.Has("product.price.read"));});
    public Task<PageResult<ProductSpecification>> SpecificationsPageAsync(Guid product,ListQuery query)=>Query((db,a)=>{
        a.Require("product.view");query.Validate();
        return db.ProductSpecificationsPageAsync(a.CompanyId,product,a.Has("product.price.read"),query);
    });
    public Task<Guid> SaveSpecificationsAsync(Guid product,long version,IReadOnlyList<ProductSpecification> changes,SpecificationImageUpload? image=null)=>Run(async(db,a)=>{
        string? imageType=null;
        if(image is not null){a.Require("product.view");a.Require("product.write");if(changes.Count!=1||changes[0].Id!=image.SpecificationId)throw new RuleViolation("上传图片须对应当前编辑的规格。");imageType=ImageContent.Validate(image.Data,ImageContent.ProductMaximumBytes);}
        await SaveSpecificationsWithinAsync(db,a,product,version,changes);
        if(image is not null)await SaveImageWithinAsync(db,a,product,version+1,image.Data,imageType!,image.Caption,image.SpecificationId,changes[0].Version+1);
        return product;
    });
    public Task<Guid> DeleteSpecificationAsync(Guid product,long version,Guid specification,long specificationVersion)=>new BusinessExecutor(current,database).Write((db,a)=>DeleteSpecificationWithinAsync(db,a,product,version,specification,specificationVersion));
    internal static async Task<ProductSpecification> PrepareSpecificationDeletion(IWorkspace db,Actor a,Guid product,long version,Guid specification,long specificationVersion,bool write=true)
    {
        a.Require("product.view");if(write)a.Require("product.delete");
        var p=await db.ProductAsync(a.CompanyId,product,false)??throw new RuleViolation("型号不存在。");BusinessExecutor.Version(p.Version,version);
        var s=(await db.ProductSpecificationsAsync(a.CompanyId,product,false)).SingleOrDefault(x=>x.Id==specification)??throw new RuleViolation("标准规格不存在或已删除。");BusinessExecutor.Version(s.Version,specificationVersion);
        if(s.IsDefault)throw new RuleViolation("默认规格不能删除，请先将其他启用规格设为默认。");
        return s;
    }
    internal static async Task<Guid> DeleteSpecificationWithinAsync(IWorkspace db,Actor a,Guid product,long version,Guid specification,long specificationVersion)
    {
        await PrepareSpecificationDeletion(db,a,product,version,specification,specificationVersion);
        await db.DeleteProductSpecificationAsync(a,product,version,specification,specificationVersion);return specification;
    }
    internal static async Task<IReadOnlyList<ProductSpecification>> PrepareSpecifications(IWorkspace db,Actor a,Guid product,long version,IReadOnlyList<ProductSpecification> changes)
    {
        a.Require("product.view");a.Require("product.write");var p=await db.ProductAsync(a.CompanyId,product,false)??throw new RuleViolation("型号不存在。");BusinessExecutor.Version(p.Version,version);
        if(changes.Count is <1 or >100||changes.Select(x=>x.Id).Distinct().Count()!=changes.Count)throw new RuleViolation("规格不能重复，单次最多修改 100 项。");
        var existing=(await db.ProductSpecificationsAsync(a.CompanyId,product,true)).ToList();var brands=await db.ProductBrandsAsync(a.CompanyId);
        foreach(var s in changes){s.Validate();if(s.ProductId!=product)throw new RuleViolation("规格不属于当前型号。");var old=existing.SingleOrDefault(x=>x.Id==s.Id);ProductBrandService.Resolve(brands,s.BrandId,old?.BrandId);
            if(old is null && s.Version!=0 || old is not null && old.Version!=s.Version)throw new RuleViolation("规格已更新，请重新加载。");
            if(s.ImageId is Guid image){var picture=await db.ProductImageAsync(a.CompanyId,image);if(picture is null||picture.ProductId!=product)throw new RuleViolation("识别图须为当前型号下的有效图片。");}
            if(!a.Has("product.price.read"))s.Prices=old?.Prices??[];else if(System.Text.Json.JsonSerializer.Serialize(s.Prices??[])!=System.Text.Json.JsonSerializer.Serialize(old?.Prices??[]))a.Require("product.price.write");
            s.PriceVersion=old?.PriceVersion??0;
            existing.RemoveAll(x=>x.Id==s.Id);existing.Add(s);
        }
        if(changes.Count(s=>s.IsDefault)>1)throw new RuleViolation("每个型号只能有一个默认规格。");
        if(changes.SingleOrDefault(s=>s.IsDefault) is {} selected)foreach(var other in existing.Where(s=>s.Id!=selected.Id))other.IsDefault=false;
        if(existing.Count(s=>s.IsDefault&&s.Active)!=1)throw new RuleViolation("请保留一个启用的默认规格。");
        if(existing.Count>100||existing.Select(x=>x.Code).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=existing.Count)throw new RuleViolation("每个型号最多 100 个规格，规格编码不能重复。");
        return existing;
    }
    internal static async Task<Guid> SaveSpecificationsWithinAsync(IWorkspace db,Actor a,Guid product,long version,IReadOnlyList<ProductSpecification> changes)
    {await PrepareSpecifications(db,a,product,version,changes);await db.SaveProductSpecificationsAsync(a,product,version,changes);return product;}
}

public sealed record SpecificationImageUpload(Guid SpecificationId,byte[] Data,string Caption);

public sealed record SpecificationPriceChange(Guid SpecificationId,long SpecificationVersion,List<PriceTier> Tiers);
public sealed record SpecificationDeletion(Guid SpecificationId,long SpecificationVersion);
public partial interface IWorkspace
{
 Task SaveSpecificationPricesAsync(Actor a,Guid product,long productVersion,SpecificationPriceChange change);
}
public sealed partial class WorkspaceService
{
 public Task<Guid> SaveSpecificationPricesAsync(Guid product,long version,SpecificationPriceChange change)=>new BusinessExecutor(current,database).Write((db,a)=>SaveSpecificationPricesWithinAsync(db,a,product,version,change));
 internal static async Task<Guid> SaveSpecificationPricesWithinAsync(IWorkspace db,Actor a,Guid product,long version,SpecificationPriceChange change)
 {
  a.Require("product.view");a.Require("product.price.read");a.Require("product.price.write");
  var p=await db.ProductAsync(a.CompanyId,product,false)??throw new RuleViolation("型号不存在。");BusinessExecutor.Version(p.Version,version);
  var s=(await db.ProductSpecificationsAsync(a.CompanyId,product,true)).SingleOrDefault(x=>x.Id==change.SpecificationId)??throw new RuleViolation("标准规格不存在或已删除。");BusinessExecutor.Version(s.Version,change.SpecificationVersion);
  if(change.Tiers.Count>0)TierPricing.Validate(change.Tiers);await db.SaveSpecificationPricesAsync(a,product,version,change);return product;
 }
}
