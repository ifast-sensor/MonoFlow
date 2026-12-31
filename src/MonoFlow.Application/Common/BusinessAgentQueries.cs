using System.Text.Json;
using System.Text.Json.Serialization;
using MonoFlow.Domain;
namespace MonoFlow.Application;

internal enum SearchView { Detail,Summary,Count }

// Shared model-facing reads. The caller supplies the actual audience. Only the chat adapter records sources.
internal static class BusinessAgentQueries
{
    // 保留 items 空数组兼容来源与进度投影。明确总数覆盖全部匹配，减少模型再读首页核对。
    internal static object CountResult(string kind,string mode,long total)=>new
    {
        kind,mode,view="count",total,scope="当前授权范围",observedAt=DateTime.UtcNow,items=Array.Empty<object>(),
        guidance="total 是本次筛选的完整匹配数，0 也是有效结果。仅统计，不返回行，无需另查列表核对。"
    };
    internal const string ContractOrderApproval="来源订单为草稿时，核对最新订单明细并补齐付款约定即可送审和批准合同。登记签署时，来源订单须已确认。";
    internal const string LineSpecificationScope="标准行引用目录 SKU，定制属性只保存在本行；目录中可复用的规格由 SKU 工具维护。";
    internal const string ShipmentSpecificationScope="直接发货可选实物型号和销售规格并填写本行定制属性；订单和租借发货沿用来源明细的规格。";
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters=true, RespectNullableAnnotations=true,
        Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    internal sealed record CustomerSearch(string Search,string Match="candidate",int Page=1,string CollectionStatus="all");
    internal static readonly object CollectionFilter=new{type="string",@enum=new[]{"all","outstanding","overdue","unknown","settled","partial","unpaid","review"},description="按可见单据筛选，依次为全部、尚有未收、逾期、待核实、已结清、部分回款、未回款、结清待复核。未收包含尚未到期款项。"};
    internal sealed record SkuSearch(string Search,int Page,string Status="active",string Kind="all",string Code="",string ProductCode="",string PriceStatus="all",bool IncludePrices=true,int Offset=0,Guid[]? Ids=null);
    internal const string OrderAdjustment="已确认订单的规格调整受行履约状态限制，可同步相关待发货单。";
    internal const string Deletion="先检查能否删除。不能删就说明原因；能删就说清要删哪条记录、哪些关联内容会一起处理。";
    internal static readonly AgentTool Customers=new("search_customers",
        "按名称、编码或业务描述查在用客户及其联系人、地址、可见合同回款汇总。按回款状态筛选时 search 可为空，汇总含该客户全部可见合同，待核实单列。match=exact 按完整名称、简称、编码或税号核对。多个候选先比对名称和税号，仍无法区分再问用户。没查到只代表当前可见范围没有匹配。",
        JsonSerializer.SerializeToElement(new{type="object",additionalProperties=false,properties=new{search=new{type="string",maxLength=100},collectionStatus=CollectionFilter,match=new{type="string",@enum=new[]{"candidate","exact"}},page=new{type="integer",minimum=1,maximum=1000000}},required=new[]{"search"}}));
    internal static readonly AgentTool Skus=new("search_sales_skus","查询未删除的 SKU 及所属产品，默认只查启用项；检查全部 SKU 时使用 status=all，含停用产品及规格，无需为此补读产品详情。search 为空时浏览；code、productCode 为精确编码筛选，ids 为精确 SKU id 筛选（一次最多 20 个，可与其他筛选叠加，此时 search 可留空）；精确筛选未命中不返回相似项；priceStatus 可筛选已配价或未配价，须有价格查看权。非空 search 检索名称、品牌、别名、规格属性和用途；兼容空格与常见连接符差异，优先返回同一 SKU 满足全部关键词的匹配，无直接匹配时补充资料与语义候选；语义结果仅为候选。按 productCode 可对照同型号各 SKU 的编码与规格属性。每次最多 20 项，total 为当前筛选范围的 SKU 总数；继续读取时保持筛选条件，使用 next 的 page、offset，next=null 表示已读完。code/id 属于 SKU，productCode/productId 属于产品；brand 为 SKU 品牌，未单独设置时沿用产品品牌；prices 中 unitPrice 为未税单价，grossUnitPrice 为含税原价，taxRate 为已配置税率；含税原价优先用于报价，不自行除税再回算；无 taxRate 不代表零税率。active 是 SKU 状态，productActive 是产品状态；普通报价或订单仅使用两者均启用的 code 作为 skuCode。image.scope=model 为型号示意图，sku 为指定识别图；图片未包含像素，不可推断外观属性。未配置、无权查看、未命中含义不同，不据名称补齐属性或成交条件。",JsonSerializer.SerializeToElement(new{type="object",additionalProperties=false,properties=new{status=new{type="string",@enum=new[]{"active","inactive","all"},description="默认 active：产品和 SKU 均启用；inactive：产品或 SKU 停用；all：全部未删除 SKU。"},kind=new{type="string",@enum=new[]{"all","goods","service"}},search=new{type="string",maxLength=100},page=new{type="integer",minimum=1,maximum=1000000},offset=new{type="integer",minimum=0,maximum=19,description="当前页内起始位置，省略为 0；续读取 next.offset。"},code=new{type="string",maxLength=100,description="精确 SKU 编码；留空不筛选。"},productCode=new{type="string",maxLength=100,description="精确产品编码；留空不筛选。"},ids=new{type="array",maxItems=20,uniqueItems=true,items=new{type="string",format="uuid"},description="精确 SKU id：本工具返回的 id、单据明细的 specificationId 或型号详情 specifications[].id；省略或空数组不筛选。"},priceStatus=new{type="string",@enum=new[]{"all","configured","unconfigured"}},includePrices=new{type="boolean",description="默认 true；仅核对规格或名称时用 false，省略价目明细和价格状态，减少返回内容。"}},required=new[]{"search","page"}}));
    internal static async Task<(object Result,List<Customer> Items,IEnumerable<Guid> ReceiptContracts)> SearchCustomers(IWorkspace db,Actor actor,IReadOnlyList<Actor> audience,CustomerSearch input,EmbeddingQuery? vector,bool group,SearchView view=SearchView.Detail)
    {
        audience.RequireAll("customer.view");
        var search=input.Search.Trim();var match=input.Match;
        if(input.CollectionStatus=="all"||match=="exact")Rules.Required(search,"客户名称或编码",100);
        if(match is not ("candidate" or "exact"))throw new RuleViolation("match 请选择 candidate 或 exact。","invalid_arguments");
        var q=new CustomerQuery{ReceiptAudience=audience,CollectionStatus=input.CollectionStatus,Search=search,ExactMatch=match=="exact",Status="active",Page=input.Page,PageSize=10,BusinessSearch=BusinessSearchService.Context(vector,audience)};
        q.Validate();
        var page=await db.CustomerPageAsync(actor,q);
        var visible=new List<Customer>();
        foreach(var item in page.Items)
        {
            var customer=await db.CustomerAsync(actor.CompanyId,item.Id);
            if(customer is not null&&audience.All(v=>ResourceAuthorization.For("customer",customer.Access).Can(v,"customer.view")))visible.Add(customer);
        }
        if(view!=SearchView.Detail){
            var items=visible.Select(c=>new{c.Id,c.Code,c.Name,c.Version});
            var ids=input.CollectionStatus=="all"?Array.Empty<Guid>():(await db.CustomerReceiptsAsync(actor,audience,visible.Select(c=>c.Id).ToArray())).Values.SelectMany(r=>r.ContractIds);
            object result=view==SearchView.Count&&!group
                ?CountResult("customer",page.SearchMode,page.Total)
                :new{mode=page.SearchMode,total=group?(long?)null:page.Total,page.Page,page.PageSize,items,scope=group?"仅群成员共同可见，不提供总数":"当前授权范围"};
            return (result,visible,ids);
        }
        var totals=await db.CustomerReceiptsAsync(actor,audience,visible.Select(c=>c.Id).ToArray());
        return (new{mode=page.SearchMode,total=group?(long?)null:page.Total,query=search,match,page.Page,page.PageSize,scope="audience_visible_active_customers",coverage=match=="exact"?"exact_matches_in_scope":"ranked_candidates",complete=(long)page.Page*page.PageSize>=page.Total,absenceMeaning="未命中仅指本次查询及当前受众可见的在用客户，不代表全公司不存在。",items=visible.Select(c=>new{receipts=totals.GetValueOrDefault(c.Id),c.Id,c.Code,c.Name,c.Version,c.TaxNo,matchKind=page.Items.Single(x=>x.Id==c.Id).MatchKind,contacts=c.Contacts.Where(x=>x.Active).Select(x=>new{x.Id,x.Name,x.JobTitle,x.Phone,x.Email,x.Primary}),addresses=c.Addresses.Where(x=>x.Active).Select(x=>new{x.Id,x.Label,x.Line,x.Recipient,x.Phone,x.DefaultShipping,x.DefaultBilling})}),hasMoreCandidates=(long)page.Page*page.PageSize<page.Total},visible,totals.Values.SelectMany(r=>r.ContractIds));
    }
    internal static async Task<(object Result,IReadOnlyList<SalesSku> Items,bool ReadPrices)> SearchSkus(IWorkspace db,Actor actor,IReadOnlyList<Actor> audience,SkuSearch input,EmbeddingQuery? vector)
    {
        audience.RequireAll("product.view");
        var offset=input.Offset;
        if(offset is <0 or >=20)throw new ToolArgumentsException("$.offset",expected:"0～19 的页内位置");
        var q=new SalesSkuQuery{Status=input.Status,Kind=input.Kind,Search=input.Search,Code=input.Code,ProductCode=input.ProductCode,Ids=input.Ids??[],PriceStatus=input.PriceStatus,Page=input.Page,PageSize=20,BusinessSearch=BusinessSearchService.Context(vector,audience)};
        q.Validate();
        var includePrices=input.IncludePrices;
        var prices=audience.CanAll("product.price.read");if(q.PriceStatus!="all")audience.RequireAll("product.price.read");var page=await db.SalesSkuPageAsync(actor.CompanyId,q,prices&&(includePrices||q.PriceStatus!="all"));
        object Row(SalesSku s){
            var row=new Dictionary<string,object?>{["id"]=s.Id,["code"]=s.Code,["name"]=s.Name,["brand"]=s.Brand,["version"]=s.Version,["active"]=s.Active,["productActive"]=s.ProductActive,["productId"]=s.ProductId,["productCode"]=s.ProductCode,["productName"]=s.ProductName,["productVersion"]=s.ProductVersion,["kind"]=s.Kind,["unit"]=s.Unit,["isDefault"]=s.IsDefault,["values"]=s.Values};
            row["matchKind"]=s.MatchKind;row["image"]=SkuImageInfo(s);
            if(includePrices)row["priceStatus"]=!prices?"restricted":s.Prices is {Count:>0}?"visible":"unconfigured";
            if(prices&&includePrices){row["prices"]=s.Prices;row["priceVersion"]=s.PriceVersion;}return row;
        }
        var observedAt=DateTime.UtcNow;
        var bounded=BuildBoundedPage(page,offset,(items,next)=>{
            var result=new Dictionary<string,object?>{["mode"]=page.SearchMode,["pricesIncluded"]=prices&&includePrices,["scope"]=new{entity="sales_sku",status=q.Status,activeOnly=q.Status=="active",includeRemoved=false,kind=q.Kind,search=q.Search,code=q.Code,productCode=q.ProductCode,ids=q.Ids,priceStatus=q.PriceStatus},["total"]=page.Total,["page"]=page.Page,["pageSize"]=page.PageSize,["offset"]=offset,["returnedCount"]=items.Count,["hasMore"]=next is not null,["next"]=next,["observedAt"]=observedAt,["items"]=items.Select(Row),["guidance"]="matchKind: exact_id 为按 SKU id 精确筛选，exact_code 为精确 SKU 编码，product_code 为所属产品编码，catalog 为目录浏览，sku_keywords 为属性匹配，product_context 为产品资料匹配，semantic_candidate 为语义候选。候选不代表满足全部条件；total 仅代表 scope 范围，当前页不代表全部规格。"};
            if(prices&&includePrices){result["priceBasis"]=items.Any(s=>s.Prices?.Any(t=>t.GrossUnitPrice.HasValue)==true)?"per_tier":"tax_exclusive";result["currency"]="CNY";}return result;
        });
        return (bounded.Result,bounded.Items,prices&&(includePrices||q.PriceStatus!="all"));
    }
    internal static object? SkuImageInfo(ProductSpecification sku)=>sku.DisplayImageId is Guid image?new{id=image,scope=sku.ImageScope,caption=sku.ImageCaption,contentIncluded=false}:null;
 // 给模型副本中的完整结果回读地址预留空间。
 internal static bool FitsToolResult(object result)=>JsonSerializer.Serialize(result,Json).Length<=AgentToolResultProjection.DefaultMaximum-512;
 // 用完整回执（含来源、警告和分页信息）判断容量，不让通用压缩再次删去已计入游标的条目。
 internal static IReadOnlyList<T> BoundedToolItems<T>(IEnumerable<T> items,Func<IReadOnlyList<T>,object> render)
 {
  var selected=new List<T>();
  foreach(var item in items){
   selected.Add(item);
   if(FitsToolResult(render(selected)))continue;
   // 单条或元数据本身超长时仍保留原始结果，沿用完整回执的回读机制。
   if(selected.Count>1)selected.RemoveAt(selected.Count-1);
   break;
  }
  return selected;
 }
 // 按完整记录控制返回大小，用 page/offset 接续读取，避免截断一条业务记录。
 internal static (object Result,IReadOnlyList<T> Items) BuildBoundedPage<T>(PageResult<T> page,int offset,Func<IReadOnlyList<T>,object?,object> render)
 {
  if(offset>0&&offset>=page.Items.Count)throw new ToolArgumentsException("$.offset",expected:"当前页有效位置；目录变化后从 offset=0 重新读取");
  object? Next(int count)=>offset+count<page.Items.Count?new{page=page.Page,offset=offset+count}:(long)page.Page*page.PageSize<page.Total?new{page=page.Page+1,offset=0}:null;
  var selected=BoundedToolItems(page.Items.Skip(offset),items=>render(items,Next(items.Count)));
  return(render(selected,Next(selected.Count)),selected);
 }
}
