using System.Text.RegularExpressions;
namespace MonoFlow.Infrastructure;

// Both catalogue entry points use the same current-row evidence, independent of index readiness.
internal static class CatalogSearchSql
{
    // Remove only known formatting separators. Character classes such as [:alnum:]
    // depend on the database locale and can discard Chinese in a C-locale database.
    internal const string Separators=" \t\r\n\f\v\u00a0\u3000-_‐‑‒–—﹣－";
    internal static string[] Terms(string search)=>search.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)
        .Select(t=>new string(t.Where(c=>!Separators.Contains(c)).ToArray()))
        .Where(t=>t.Length>0).Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(t=>(char.IsDigit(t[0])?"(?<![0-9])":"")+Regex.Escape(t)+(char.IsDigit(t[^1])?"(?![0-9])":"")).ToArray();

    const string ProductFields="p.code,p.name,p.tags::text,(SELECT string_agg(a.alias,chr(31)) FROM product_aliases a WHERE a.company_id=p.company_id AND a.product_id=p.id AND a.active)";
    static string Match(string fields)=>$"cardinality(@catalogTerms)>0 AND NOT EXISTS(SELECT 1 FROM unnest(@catalogTerms) term WHERE translate(concat_ws(chr(31),{fields}),@catalogSeparators,'') !~* term)";
    internal static readonly string ProductMatch=Match(ProductFields+",pb.name");
    internal static readonly string SkuMatch=Match(ProductFields+",coalesce(sb.name,pb.name),s.code,s.name,s.values_json::text");
    internal const string SkuFrom="FROM product_specifications s JOIN products p ON p.company_id=s.company_id AND p.id=s.product_id LEFT JOIN product_brands sb ON sb.company_id=s.company_id AND sb.id=s.brand_id LEFT JOIN product_brands pb ON pb.company_id=p.company_id AND pb.id=p.brand_id";
    internal const string ProductSkuFrom="FROM product_specifications s LEFT JOIN product_brands sb ON sb.company_id=s.company_id AND sb.id=s.brand_id";
    internal const string ProductSkuScope="s.company_id=p.company_id AND s.product_id=p.id AND s.removed_at IS NULL AND (@Status<>'active' OR s.active)";
}
