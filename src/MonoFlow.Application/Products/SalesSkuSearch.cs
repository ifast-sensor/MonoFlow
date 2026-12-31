using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed class SalesSkuQuery : ListQuery
{
    // 销售默认仅查可用项；目录维护可显式包含停用项，已删除项始终排除。
    public string Status {get;set;}="active";
    public string Kind {get;set;}="all";
    public string Code {get;set;}="";
    public string ProductCode {get;set;}="";
    public Guid[] Ids {get;set;}=[];
    public string PriceStatus {get;set;}="all";
    public override void Validate()
    {
        base.Validate();Code=Code.Trim();ProductCode=ProductCode.Trim();Rules.Length(Code,100);Rules.Length(ProductCode,100);
        if(Ids.Length>20)throw new RuleViolation("按 SKU id 精确筛选一次最多 20 个。");
        if(Ids.Any(id=>id==Guid.Empty)||Ids.Distinct().Count()!=Ids.Length)throw new RuleViolation("SKU id 筛选须为不重复的有效 UUID。");
        if(Status is not("active" or "inactive" or "all"))throw new RuleViolation("SKU 状态筛选无效。");
        if(Kind!="all"&&!ProductKinds.Contains(Kind))throw new RuleViolation("目录类型筛选无效。");
        if(PriceStatus is not("all" or "configured" or "unconfigured"))throw new RuleViolation("价目筛选条件无效。");
    }
}

// A live sales selection joins a SKU with its parent; commercial snapshots stay on sales lines.
public sealed class SalesSku : ProductSpecification
{
    public string Kind {get;set;}=ProductKinds.Goods;
    public string ProductCode {get;set;}="";
    public string ProductName {get;set;}="";
    public long ProductVersion {get;set;}
    public bool ProductActive {get;set;}
    public string Unit {get;set;}="";
    public string MatchKind {get;set;}="";
}
public partial interface IWorkspace
{
    Task<PageResult<SalesSku>> SalesSkuPageAsync(Guid company,SalesSkuQuery query,bool prices);
}
public sealed partial class WorkspaceService
{
    public async Task<PageResult<SalesSku>> SalesSkuPageAsync(SalesSkuQuery query)
    {
        query.Validate();
        var actor=await Run((db,a)=>{a.Require("product.view");if(query.PriceStatus!="all")a.Require("product.price.read");return Task.FromResult(a);});
        using var user=DocumentWorkContext.Use(actor.CompanyId,actor.Id);
        if(query.Code.Length==0&&query.ProductCode.Length==0&&query.Ids.Length==0)await BusinessSearchService.PrepareAsync(query,embedding);
        return await Run((db,a)=>{a.Require("product.view");return db.SalesSkuPageAsync(a.CompanyId,query,a.Has("product.price.read"));});
    }
}
