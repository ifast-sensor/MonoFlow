using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
    public async Task<PageResult<Product>> ProductPageAsync(Guid company,ProductQuery q,bool includeSkuExamples=true)
    {
        const string where="p.company_id=@company AND (@Status='all' OR p.active=(@Status='active')) AND (@CategoryId::uuid IS NULL OR p.category_id=@CategoryId) AND (@Kind='all' OR p.kind=@Kind) AND (@Fulfillment='all' OR p.fulfillment_blocked=(@Fulfillment='blocked'))";
        const string from="FROM products p JOIN product_categories c ON c.id=p.category_id AND c.company_id=p.company_id LEFT JOIN product_brands pb ON pb.company_id=p.company_id AND pb.id=p.brand_id";
        var skuScope=CatalogSearchSql.ProductSkuScope;
        var skuFrom=CatalogSearchSql.ProductSkuFrom;
        var lexical=$"({CatalogSearchSql.ProductMatch}) OR EXISTS(SELECT 1 {skuFrom} WHERE {skuScope} AND ({CatalogSearchSql.SkuMatch}))";
        var exact=$"lower(p.code)=ANY(@searchTokens) OR lower(p.name)=lower(@searchExact) OR EXISTS(SELECT 1 FROM product_aliases a WHERE a.company_id=p.company_id AND a.product_id=p.id AND a.active AND lower(a.alias)=lower(@searchExact)) OR lower(pb.name)=lower(@searchExact) OR EXISTS(SELECT 1 {skuFrom} WHERE {skuScope} AND (lower(s.code)=ANY(@searchTokens) OR lower(coalesce(sb.name,pb.name))=lower(@searchExact)))";
        var select=$"p.*,coalesce(nullif((SELECT string_agg(DISTINCT coalesce(sb.name,pb.name), ' / ' ORDER BY coalesce(sb.name,pb.name)) {skuFrom} WHERE s.company_id=p.company_id AND s.product_id=p.id AND s.removed_at IS NULL),''),pb.name,'') AS brand,c.name AS category_name";
        var order=q.Sort switch{"code"=>"p.code,p.id","name"=>"p.name,p.id",_=>"p.updated_at DESC,p.id"};
        var terms=CatalogSearchSql.Terms(q.Search);
        var args=new{company,q.Search,q.Status,q.CategoryId,q.Fulfillment,q.Kind,catalogTerms=terms,catalogSeparators=CatalogSearchSql.Separators};
        PageResult<Product>? result=null;
        if(terms.Length>0)
        {
            var keywords=new ListQuery{Search=q.Search,Page=q.Page,PageSize=q.PageSize,BusinessSearch=q.BusinessSearch is {} context?context with{Vector=null}:null};
            var direct=await BusinessPageAsync<Product>(select,from,where+$" AND (({exact}) OR ({lexical}))",order,args,keywords,"product","p",lexical,exact,matchEvidence:true);
            if(direct.Total>0)result=direct;
        }
        result??=await BusinessPageAsync<Product>(select,from,where,order,args,q,"product","p",lexical,exact,matchEvidence:true);
        if(includeSkuExamples&&terms.Length>0&&result.Items.Count>0)
        {
            // Bounded examples, read in one batch. No price data or unreturned products are exposed.
            var matches=await Query<SalesSku>($"""
                SELECT * FROM (
                  SELECT s.id,s.product_id,s.code,s.name,s.active,s.version,coalesce(sb.name,pb.name,'') AS brand,s.values_json::text,
                    row_number() OVER(PARTITION BY p.id ORDER BY CASE WHEN lower(s.code)=ANY(@searchTokens) THEN 0 ELSE 1 END,s.is_default DESC,s.code,s.id) AS position
                  {CatalogSearchSql.SkuFrom}
                  WHERE p.company_id=@company AND p.id=ANY(@products) AND {skuScope} AND ({CatalogSearchSql.SkuMatch})
                ) matched WHERE position<=3 ORDER BY product_id,position
                """,new{company,products=result.Items.Select(p=>p.Id).ToArray(),q.Status,catalogTerms=terms,catalogSeparators=CatalogSearchSql.Separators,searchTokens=SearchTokens(q.Search)});
            var byProduct=matches.ToLookup(s=>s.ProductId);
            foreach(var product in result.Items)product.MatchedSkus=byProduct[product.Id].Select(s=>new ProductSkuMatch(s.Id,s.Code,s.Name,s.Brand,s.Active,s.Version,s.Values)).ToArray();
        }
        return result;
    }
}
