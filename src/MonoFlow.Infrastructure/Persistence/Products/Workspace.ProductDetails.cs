using Dapper;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    private async Task TouchProduct(Actor a, Guid product, long version)
    {
        Changed(await Execute("UPDATE products SET version=version+1,updated_by=@Id,updated_at=now() WHERE company_id=@CompanyId AND id=@product AND version=@version",new {a.Id,a.CompanyId,product,version}));
    }
    public Task<IReadOnlyList<ParameterDefinition>> ParameterDefinitionsAsync(Guid company, Guid category) => Query<ParameterDefinition>("SELECT * FROM product_parameter_definitions WHERE company_id=@company AND category_id=@category ORDER BY sort_order,key", new {company,category});
    public async Task SaveParameterDefinitionAsync(Actor a, ParameterDefinition d)
    {
        var old = await One<ParameterDefinition>("SELECT * FROM product_parameter_definitions WHERE company_id=@CompanyId AND id=@Id",new {a.CompanyId,d.Id});
        if (!await connection.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM product_categories WHERE company_id=@CompanyId AND id=@CategoryId AND (active OR @existing))",new{a.CompanyId,d.CategoryId,existing=old is not null},transaction)) throw new RuleViolation("分类不存在或已停用。");
        if (old is not null && (old.CategoryId != d.CategoryId || old.Key != d.Key || old.Kind != d.Kind || old.Unit != d.Unit))
            throw new RuleViolation("参数保存后不能改变分类、编码、类型或单位；请停用旧定义并新建参数，避免改变已有值的含义。");
        if(d.Active && (old is null || !old.Active) && await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM product_parameter_definitions WHERE company_id=@CompanyId AND category_id=@CategoryId AND active",new {a.CompanyId,d.CategoryId},transaction)>=100) throw new RuleViolation("每个分类最多启用 100 项参数。");
        var args = new {a.CompanyId,d.Id,d.CategoryId,d.Key,d.Label,d.Kind,d.Unit,d.Required,d.SortOrder,d.Active,d.Version};
        if (d.Version == 0) await Execute("INSERT INTO product_parameter_definitions(id,company_id,category_id,key,label,kind,unit,required,sort_order,active) VALUES(@Id,@CompanyId,@CategoryId,@Key,@Label,@Kind,@Unit,@Required,@SortOrder,@Active)",args);
        else Changed(await Execute("UPDATE product_parameter_definitions SET label=@Label,required=@Required,sort_order=@SortOrder,active=@Active,version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version",args));
        // Every affected form becomes stale when its parameter schema changes.
        await Execute("UPDATE products SET version=version+1 WHERE company_id=@CompanyId AND category_id=@CategoryId",args);
        await Audit(a,"product.parameter.define",d.Id,$"参数 {d.Key} / {d.Label}；类型 {d.Kind}；单位 {d.Unit}；必填 {d.Required}；启用 {d.Active}");
    }
    public Task<IReadOnlyList<ParameterValue>> ParameterValuesAsync(Guid company,Guid product) => Query<ParameterValue>("SELECT definition_id,number_value,text_value,bool_value FROM product_parameter_values WHERE company_id=@company AND product_id=@product",new {company,product});
    public async Task SaveParameterValuesAsync(Actor a,Guid product,long version,IReadOnlyList<ParameterValue> values)
    {
        await TouchProduct(a,product,version);
        // Inactive definitions retain historical values and cannot be overwritten by a stale form.
        await Execute("DELETE FROM product_parameter_values v USING product_parameter_definitions d WHERE v.definition_id=d.id AND v.company_id=@CompanyId AND v.product_id=@product AND d.active",new {a.CompanyId,product});
        foreach(var v in values)
            await Execute("INSERT INTO product_parameter_values VALUES(@CompanyId,@product,@DefinitionId,@NumberValue,@TextValue,@BoolValue)",new {a.CompanyId,product,v.DefinitionId,v.NumberValue,v.TextValue,v.BoolValue});
        await Audit(a,"product.parameter.save",product,$"保存 {values.Count} 项技术参数；型号版本 {version} → {version+1}");
    }
    public Task<IReadOnlyList<ProductImage>> ProductImagesAsync(Guid company,Guid product) => Query<ProductImage>("SELECT * FROM product_images_read WHERE company_id=@company AND product_id=@product AND active ORDER BY is_cover DESC,sort_order,created_at,id",new {company,product});
    public Task<ProductImage?> ProductImageAsync(Guid company,Guid id) => One<ProductImage>("SELECT * FROM product_images_read WHERE company_id=@company AND id=@id AND active",new {company,id});
    public async Task AddProductImageAsync(Actor a,Guid product,long version,byte[] data,string contentType,string caption,Guid? specification=null,long? specificationVersion=null)
    {
        await TouchProduct(a,product,version);
        var shared=specification is null;
        var count=await connection.ExecuteScalarAsync<int>("SELECT count(*) FROM product_images_read WHERE company_id=@CompanyId AND product_id=@product AND active AND is_shared=@shared",new {a.CompanyId,product,shared},transaction);
        if(count>=(shared?8:100))throw new RuleViolation(shared?"每个型号最多保留 8 张启用图片。":"规格识别图库已满，请先移除不用的图片。");
        var key=Guid.NewGuid();var fileId=await fileService.UploadAsync(a,"product-image",contentType,data,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)));
        await Execute("INSERT INTO product_images(id,company_id,product_id,file_id,caption,is_cover,sort_order,created_by,is_shared) VALUES(@key,@CompanyId,@product,@fileId,@caption,@cover,@sort,@Id,@shared)",new{key,a.CompanyId,product,fileId,caption,cover=shared&&count==0,sort=count*10,a.Id,shared});
        if(specification is not null)Changed(await Execute("UPDATE product_specifications SET image_id=@key,version=version+1 WHERE company_id=@CompanyId AND product_id=@product AND id=@specification AND version=@specificationVersion AND removed_at IS NULL",new{a.CompanyId,product,specification,specificationVersion,key}));
        await Audit(a,"product.image.upload",product,$"图片 {key}；{contentType}；{data.Length} 字节");
    }
    public async Task ChangeProductImageAsync(Actor a,Guid product,Guid image,long version,string action,string caption,int sortOrder)
    {
        await TouchProduct(a,product,version);
        var old=await ProductImageAsync(a.CompanyId,image);
        if(old is null || old.ProductId!=product)throw new RuleViolation("图片不属于当前型号或已移除。");
        if(action=="cover"&&!old.IsShared)throw new RuleViolation("规格识别图不能设为型号封面。");
        if(action=="remove"&&await One<bool>("SELECT EXISTS(SELECT 1 FROM product_specifications WHERE company_id=@CompanyId AND product_id=@product AND image_id=@image AND removed_at IS NULL)",new{a.CompanyId,product,image}))throw new RuleViolation("图片仍被销售规格使用，请先更换或清除规格识别图。");
        var args=new {a.CompanyId,product,image,caption,sortOrder};
        if(action=="cover")await Execute("UPDATE product_images SET is_cover=false WHERE company_id=@CompanyId AND product_id=@product AND active",args);
        if(action=="remove")
        {
            await Execute("UPDATE product_images SET active=false,is_cover=false WHERE company_id=@CompanyId AND id=@image",args);
            if(old.IsCover)await Execute("UPDATE product_images SET is_cover=true WHERE id=(SELECT id FROM product_images_read WHERE company_id=@CompanyId AND product_id=@product AND active AND is_shared ORDER BY sort_order,created_at,id LIMIT 1)",args);
        }
        else await Execute("UPDATE product_images SET caption=@caption,sort_order=@sortOrder,is_cover=CASE WHEN @action='cover' THEN true ELSE is_cover END WHERE company_id=@CompanyId AND id=@image",new {a.CompanyId,image,caption,sortOrder,action});
        await Audit(a,"product.image."+action,product,$"图片 {image}；说明 {caption}；排序 {sortOrder}");
    }
    public Task<AliasSubmission?> AliasSubmissionAsync(Guid company, Guid id) => One<AliasSubmission>("SELECT id,product_id,term,source,status,reason,version FROM product_alias_submissions WHERE company_id=@company AND id=@id", new {company,id});
    public async Task SubmitAliasAsync(Actor a,AliasSubmission s)
    {
        if(s.ProductId is not null && !await connection.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM products WHERE company_id=@CompanyId AND id=@ProductId AND active)",new {a.CompanyId,s.ProductId},transaction))throw new RuleViolation("型号不存在或已停用。");
        await Execute("INSERT INTO product_alias_submissions(id,company_id,product_id,term,source,submitted_by) VALUES(@Id,@CompanyId,@ProductId,@Term,@Source,@by)",new {s.Id,a.CompanyId,s.ProductId,s.Term,s.Source,by=a.Id});
        await Audit(a,"product.alias.submit",s.Id,$"叫法 {s.Term}；来源 {s.Source}；等待审核");
    }
    public async Task ReviewAliasAsync(Actor a,Guid submission,long version,Guid? product,bool approve,string reason,bool acknowledgeAmbiguity)
    {
        var row=await One<AliasSubmission>("SELECT id,product_id,term,status,version FROM product_alias_submissions WHERE id=@submission AND company_id=@CompanyId FOR UPDATE",new {submission,a.CompanyId});
        if(row is null || row.Status!="pending" || row.Version!=version)throw new RuleViolation("提交已被处理或发生变化，请刷新。");
        if(approve)
        {
            if(product is null || !await connection.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM products WHERE id=@product AND company_id=@CompanyId AND active)",new {product,a.CompanyId},transaction))throw new RuleViolation("请选择启用的具体型号。");
            var conflicts=await connection.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM products p WHERE p.company_id=@CompanyId AND p.active AND p.id<>@product AND (p.code=@Term OR EXISTS(SELECT 1 FROM product_aliases x WHERE x.product_id=p.id AND x.alias=@Term AND x.active)))",new {a.CompanyId,product,row.Term},transaction);
            if(conflicts && !acknowledgeAmbiguity)throw new RuleViolation("该叫法还对应其他型号；请明确确认保留多候选，不能自动确定型号。");
            await Execute("INSERT INTO product_aliases(company_id,product_id,alias,active,reviewed_by,reviewed_at) VALUES(@CompanyId,@product,@Term,true,@Id,now()) ON CONFLICT(product_id,alias) DO UPDATE SET active=true,reviewed_by=excluded.reviewed_by,reviewed_at=excluded.reviewed_at",new {a.CompanyId,product,row.Term,a.Id});
            await Execute("UPDATE products SET version=version+1,updated_at=now(),updated_by=@Id WHERE id=@product AND company_id=@CompanyId",new {a.Id,product,a.CompanyId});
        }
        await Execute("UPDATE product_alias_submissions SET status=@status,product_id=CASE WHEN @approve THEN @product::uuid ELSE product_id END,reviewed_by=@Id,reviewed_at=now(),reason=@reason,version=version+1 WHERE id=@submission AND company_id=@CompanyId",new {status=approve?"approved":"rejected",approve,product,a.Id,reason,submission,a.CompanyId});
        await Audit(a,approve?"product.alias.approve":"product.alias.reject",submission,$"叫法 {row.Term}；{reason}；保留多候选 {acknowledgeAmbiguity}");
    }
    public async Task DisableAliasAsync(Actor a,Guid product,long version,string term,string reason)
    {
        await TouchProduct(a,product,version);
        Changed(await Execute("UPDATE product_aliases SET active=false WHERE company_id=@CompanyId AND product_id=@product AND alias=@term AND active",new {a.CompanyId,product,term}));
        await Audit(a,"product.alias.disable",product,$"叫法 {term}；{reason}");
    }
}
