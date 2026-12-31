using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
    public async Task<PageResult<SalesSku>> SalesSkuPageAsync(Guid company,SalesSkuQuery q,bool prices)
    {
        q.Validate();
        if(q.PriceStatus!="all"&&!prices)throw new RuleViolation("无权按价目状态筛选。");
        var lexical=CatalogSearchSql.SkuMatch;
        const string exact="lower(s.code)=ANY(@searchTokens) OR lower(p.name)=lower(@searchExact) OR lower(p.code)=lower(@searchExact) OR lower(coalesce(sb.name,pb.name))=lower(@searchExact)";
        var select=$"s.id,s.product_id,s.brand_id,coalesce(sb.name,pb.name,'') AS brand,s.code,s.name,s.active,s.is_default,s.version,s.values_json::text,s.image_id,coalesce(si.id,mi.id) AS display_image_id,coalesce(si.caption,mi.caption,'') AS image_caption,p.code AS product_code,p.name AS product_name,p.version AS product_version,p.active AS product_active,p.kind,p.unit,{(prices?"s.price_version,coalesce(v.tiers_json,'[]'::jsonb)::text AS prices_json":"0::bigint AS price_version,NULL::text AS prices_json")}";
        var from=CatalogSearchSql.SkuFrom+" LEFT JOIN sku_price_versions v ON v.specification_id=s.id AND v.revision=s.price_version "+SpecificationImageJoin;
        var where="p.company_id=@company AND (@Kind='all' OR p.kind=@Kind) AND s.removed_at IS NULL";
        where+=q.Status switch{"active"=>" AND p.active AND s.active","inactive"=>" AND (NOT p.active OR NOT s.active)",_=>""};
        if(q.Code.Length>0)where+=" AND lower(s.code)=lower(@code)";
        if(q.ProductCode.Length>0)where+=" AND lower(p.code)=lower(@productCode)";
        if(q.Ids.Length>0)where+=" AND s.id=ANY(@ids)";
        if(q.PriceStatus!="all")where+=" AND jsonb_array_length(coalesce(v.tiers_json,'[]'::jsonb))"+(q.PriceStatus=="configured"?">0":"=0");
        const string order="CASE WHEN lower(s.code)=lower(@searchExact) THEN 0 ELSE 1 END,p.name,s.is_default DESC,s.code,s.id";
        var terms=CatalogSearchSql.Terms(q.Search);
        var args=new{company,q.Kind,q.Search,q.Code,q.ProductCode,ids=q.Ids,searchExact=q.Search,searchTokens=SearchTokens(q.Search),catalogTerms=terms,catalogSeparators=CatalogSearchSql.Separators};
        if(terms.Length>0)
        {
            // All keywords must match this SKU; sibling attributes cannot satisfy this row.
            var rowMatch=lexical;
            var exactExists=$"EXISTS(SELECT 1 {from} WHERE {where} AND ({exact}))";
            var keywords=new ListQuery{Search=q.Search,Page=q.Page,PageSize=q.PageSize,BusinessSearch=q.BusinessSearch is { } context?context with{Vector=null}:null};
            var matches=await BusinessPageAsync<SalesSku>(select+",CASE WHEN lower(s.code)=ANY(@searchTokens) THEN 'exact_code' WHEN lower(p.code)=lower(@searchExact) OR lower(p.name)=lower(@searchExact) THEN 'product_context' ELSE 'sku_keywords' END AS match_kind",from,where+$" AND (({exact}) OR (NOT {exactExists} AND ({rowMatch})))",order,args,keywords,"product","p",rowMatch,exact);
            if(matches.Total>0)return matches;
        }
        // Only widen to indexed context or semantic candidates when direct matches are absent.
        var matchKind=string.IsNullOrWhiteSpace(q.Search)?q.Ids.Length>0?"'exact_id'":q.Code.Length>0?"'exact_code'":q.ProductCode.Length>0?"'product_code'":"'catalog'":SearchMatchKind("lower(s.code)=ANY(@searchTokens)",lexical,"exact_code","sku_keywords");
        var page=await BusinessPageAsync<SalesSku>(select+$",{matchKind} AS match_kind",from,where,order,args,q,"product","p",lexical,exact);
        return q.Search.Length==0&&(q.Ids.Length>0||q.Code.Length>0||q.ProductCode.Length>0)?page with{SearchMode="exact"}:page;
    }
}
