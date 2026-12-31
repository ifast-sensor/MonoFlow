using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class WorkspaceService
{
    public Task<IReadOnlyList<ParameterDefinition>> ParameterDefinitionsAsync(Guid category) => Query((db, a) => { a.Require("product.view"); return db.ParameterDefinitionsAsync(a.CompanyId, category); });
    public Task<Guid> SaveParameterDefinitionAsync(ParameterDefinition definition) => Run((db, a) => SaveParameterDefinitionWithinAsync(db, a, definition));
    // Shared transaction boundary for the page and confirmed agent proposals.
    public static async Task<Guid> SaveParameterDefinitionWithinAsync(IWorkspace db, Actor a, ParameterDefinition definition)
    {
        a.Require("product.write"); definition.Validate(); await db.SaveParameterDefinitionAsync(a, definition); return definition.Id;
    }
    public Task<IReadOnlyList<ParameterValue>> ParameterValuesAsync(Guid product) => Query((db, a) => { a.Require("product.view"); return db.ParameterValuesAsync(a.CompanyId, product); });
    public Task<Guid> SaveParameterValuesAsync(Guid product, long version, IReadOnlyList<ParameterValue> values) => Run((db, a) => SaveParameterValuesWithinAsync(db, a, product, version, values));
    internal static async Task<Guid> SaveParameterValuesWithinAsync(IWorkspace db, Actor a, Guid product, long version, IReadOnlyList<ParameterValue> values)
    {
        a.Require("product.write"); var p = await db.ProductAsync(a.CompanyId, product, false) ?? throw new RuleViolation("型号不存在。");
        ProductParameters.Validate(await db.ParameterDefinitionsAsync(a.CompanyId, p.CategoryId), values);
        await db.SaveParameterValuesAsync(a, product, version, values); return product;
    }
    public Task<IReadOnlyList<ProductImage>> ImagesAsync(Guid product) => Query((db, a) => { a.Require("product.view"); return db.ProductImagesAsync(a.CompanyId, product); });
    public Task<ProductImage> ImageAsync(Guid id) => Query(async (db, a) => { a.Require("product.view"); return await db.ProductImageAsync(a.CompanyId, id) ?? throw new RuleViolation("图片不存在或不可访问。"); });
    public async Task UploadImageAsync(Guid product, long version, Stream input, string caption, CancellationToken cancellationToken = default)
    {
        Rules.Length(caption, 200);
        await Run(async (db, a) => { a.Require("product.write"); if (await db.ProductAsync(a.CompanyId, product, false) is null) throw new RuleViolation("型号不存在。"); return true; });
        var upload=await PrepareProductImageAsync(input,caption,cancellationToken);var data=upload.Data;var type=ImageContent.Validate(data,ImageContent.ProductMaximumBytes);
        await Run((db,a)=>SaveImageWithinAsync(db,a,product,version,data,type,caption));
    }
    public async Task<SpecificationImageUpload> PrepareProductImageAsync(Stream input,string caption,CancellationToken token=default)
    {
        await Run((db,a)=>{a.Require("product.write");return Task.FromResult(true);});
        using var content=new MemoryStream();var buffer=new byte[65536];int count;
        while((count=await input.ReadAsync(buffer,token))>0){if(content.Length+count>FileUploadLimits.MaximumBytes)throw new RuleViolation("请选择非空且不超过 50 MB 的图片。");await content.WriteAsync(buffer.AsMemory(0,count),token);}
        var data=content.ToArray();if(images is not null)data=(await images.OptimizeAsync(data,ImageUsage.Product,token)).Data;
        ImageContent.Validate(data,ImageContent.ProductMaximumBytes);return new(Guid.Empty,data,caption);
    }
    public Task<Guid> ChangeImageAsync(Guid product, Guid image, long version, string action, string caption, int sortOrder) => Run((db, a) => ChangeImageWithinAsync(db, a, product, image, version, action, caption, sortOrder));
    public static async Task<Guid> SaveImageWithinAsync(IWorkspace db, Actor a, Guid product, long version, byte[] data, string contentType, string caption, Guid? specification=null, long? specificationVersion=null)
    {
        a.Require("product.write"); if (await db.ProductAsync(a.CompanyId, product, false) is null) throw new RuleViolation("型号不存在。");
        if(specification is Guid sku){a.Require("product.view");var item=(await db.ProductSpecificationsAsync(a.CompanyId,product,false)).SingleOrDefault(s=>s.Id==sku)??throw new RuleViolation("标准规格不存在或已删除。");BusinessExecutor.Version(item.Version,specificationVersion??0);}
        Rules.Length(caption, 200); await db.AddProductImageAsync(a, product, version, data, contentType, caption.Trim(),specification,specificationVersion); return product;
    }
    internal static async Task<Guid> SetSpecificationImageWithinAsync(IWorkspace db,Actor a,Guid product,long version,Guid specification,long specificationVersion,Guid? image)
    {
        a.Require("product.view");a.Require("product.write");
        var item=(await db.ProductSpecificationsAsync(a.CompanyId,product,true)).SingleOrDefault(s=>s.Id==specification)??throw new RuleViolation("标准规格不存在或已删除。");BusinessExecutor.Version(item.Version,specificationVersion);item.ImageId=image;
        return await SaveSpecificationsWithinAsync(db,a,product,version,[item]);
    }
    public static async Task<Guid> ChangeImageWithinAsync(IWorkspace db, Actor a, Guid product, Guid image, long version, string action, string caption, int sortOrder)
    {
        a.Require("product.write"); Rules.Length(caption, 200);
        if (action is not ("update" or "cover" or "remove") || sortOrder is < 0 or > 9999) throw new RuleViolation("图片操作或顺序无效。");
        await db.ChangeProductImageAsync(a, product, image, version, action, caption.Trim(), sortOrder); return product;
    }
    public Task<Guid> SubmitAliasAsync(AliasSubmission submission) => Run((db, a) => SubmitAliasWithinAsync(db, a, submission));
    internal static async Task<Guid> SubmitAliasWithinAsync(IWorkspace db, Actor a, AliasSubmission submission)
    {
        a.Require("product.view"); a.Require("product.alias.submit"); submission.Term = AliasSubmission.Normalize(submission.Term);
        submission.Source = Rules.Required(submission.Source, "叫法来源", 500);
        await db.SubmitAliasAsync(a, submission); return submission.Id;
    }
    public Task<Guid> ReviewAliasAsync(Guid submission, long version, Guid? product, bool approve, string reason, bool acknowledgeAmbiguity) => Run((db, a) => ReviewAliasWithinAsync(db, a, submission, version, product, approve, reason, acknowledgeAmbiguity));
    internal static async Task<Guid> ReviewAliasWithinAsync(IWorkspace db, Actor a, Guid submission, long version, Guid? product, bool approve, string reason, bool acknowledgeAmbiguity)
    {
        a.Require("product.view"); a.Require("product.alias.review"); reason = Rules.Required(reason, "审核说明", 500);
        await db.ReviewAliasAsync(a, submission, version, product, approve, reason, acknowledgeAmbiguity); return submission;
    }
    public Task<Guid> DisableAliasAsync(Guid product, long version, string term, string reason) => Run((db, a) => DisableAliasWithinAsync(db, a, product, version, term, reason));
    internal static async Task<Guid> DisableAliasWithinAsync(IWorkspace db, Actor a, Guid product, long version, string term, string reason)
    {
        a.Require("product.view"); a.Require("product.alias.review"); await db.DisableAliasAsync(a, product, version, AliasSubmission.Normalize(term), Rules.Required(reason, "停用说明", 500)); return product;
    }
}
