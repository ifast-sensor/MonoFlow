using static MonoFlow.Application.BusinessAgentQueries;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 static void AddProductReadTools(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("product.view"))return;
  tools.Add(new("list_products","浏览、统计当前授权产品目录。search 为空表示全部型号；status 指定全部、启用或停用。total 是当前筛选范围的真实型号数，items 只是其中一部分；继续读取时保持筛选条件，使用 next 的 page、offset，next=null 表示已读完。返回分类、标签、说明；目录价格仅代表默认 SKU；SKU 价目及规格可用 search_sales_skus 查询，型号参数和图片用 get_product 或 get_products，需要资料证据时检索 search_knowledge。只读，不把当前返回数量当作总数。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":["all","goods","service"],"description":"按目录类型筛选，与分类独立；省略为 all"},"search":{"type":"string","maxLength":100},"status":{"type":"string","enum":["all","active","inactive"]},"page":{"type":"integer","minimum":1,"maximum":1000000},"offset":{"type":"integer","minimum":0,"maximum":19,"description":"当前页内起始位置，省略为 0；续读取 next.offset。"}},"required":["search","status","page"]}""")));
  const string parts="\"sections\":{\"type\":\"array\",\"uniqueItems\":true,\"items\":{\"type\":\"string\",\"enum\":[\"parameters\",\"specifications\",\"images\"]}},\"page\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":1000000}";
  var productId=JsonSerializer.Serialize(ProductIdField());
  tools.Add(new("get_product","读取型号概览和默认 SKU。sections 按需选择 parameters 参数、specifications 规格（含停用）、images 图片；每部分 20 条，用 page 翻页。specifications 返回该型号各 SKU 的 id、code 与规格属性。价格按全体受众权限返回，未读部分不代表没有。",ToolSchema("{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"id\":"+productId+","+parts+"},\"required\":[\"id\"]}")));
  tools.Add(new("get_products","批量读取 1～10 个型号；概览、sections/page 与 get_product 相同。响应过大按 remainingIds 继续，oversizedIds 改用 get_product。型号不存在时整批返回错误及具体位置，核对后重试。specifications 返回该型号各 SKU 的 id、code 与规格属性。",ToolSchema("{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"ids\":{\"type\":\"array\",\"minItems\":1,\"maxItems\":10,\"uniqueItems\":true,\"items\":"+productId+"},"+parts+"},\"required\":[\"ids\"]}")));

 }
 static async Task<(string Text,bool Prepared)> QueryProducts(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,Guid conversation,AgentCall call,JsonElement args,AgentGuard guard,EmbeddingQuery? vector=null,bool persist=true)
 {
  audience.RequireAll("product.view");
  object result;
  if(call.Name=="list_products")
  {
   CheckOptional(args,["search","status","page"],"kind","offset");var offset=ReadPageOffset(args);var requestedPage=ReadInteger(args.GetProperty("page"),"$.page");if(requestedPage is <1 or >1000000)throw new ToolArgumentsException("$.page",expected:"1～1000000 的整数页码");var query=new ProductQuery{Kind=args.TryGetProperty("kind",out var kind)?ReadText(kind,"$.kind"):"all",Search=ReadText(args.GetProperty("search"),"$.search"),Status=ReadText(args.GetProperty("status"),"$.status"),Page=(int)requestedPage,PageSize=20,Sort="code",BusinessSearch=BusinessSearchService.Context(vector,audience)};query.Validate();
   var page=await db.ProductPageAsync(a.CompanyId,query);
   var observedAt=DateTime.UtcNow;
   var bounded=BuildBoundedPage(page,offset,(items,next)=>new{mode=page.SearchMode,scope="current_company_authorized_products",filters=new{query.Search,query.Status,query.Kind},page.Total,page.Page,page.PageSize,offset,returnedCount=items.Count,hasMore=next is not null,next,observedAt,items=items.Select(p=>new{p.Id,p.Code,p.Name,p.Kind,p.CategoryName,p.Tags,p.Unit,p.BrandId,p.Brand,p.Description,p.Active,p.FulfillmentBlocked,p.Version})});
   foreach(var p in bounded.Items)guard.Products.Add(p.Id);
   result=bounded.Result;
  }
  else
  {
   var batch=call.Name=="get_products";CheckOptional(args,[batch?"ids":"id"],"sections","page");
   var sections=new HashSet<string>(StringComparer.Ordinal);
   if(args.TryGetProperty("sections",out var selected)){
    if(selected.ValueKind!=JsonValueKind.Array)throw new ToolArgumentsException("$.sections");
    foreach(var section in selected.EnumerateArray()){var name=ReadText(section,"$.sections[]");if(name is not("parameters" or "specifications" or "images")||!sections.Add(name))throw new ToolArgumentsException("$.sections");}
   }
   var page=args.TryGetProperty("page",out var pageValue)?ReadInteger(pageValue,"$.page"):1;
   if(page is <1 or >1000000)throw new ToolArgumentsException("$.page");
   Guid[] ids;
   if(batch){var source=args.GetProperty("ids");if(source.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.ids","1～10 个型号 id 组成的 JSON 数组；单个型号请用 get_product",source);var parsed=new List<Guid>();var index=0;foreach(var value in source.EnumerateArray())parsed.Add(ReadReference(value,$"$.ids[{index++}]"));ids=[..parsed];}
   else ids=[ReadReference(args.GetProperty("id"),"$.id")];
   if(ids.Length is <1 or >10||ids.Distinct().Count()!=ids.Length)throw new ToolArgumentsException("$.ids",expected:"1～10 个不同的已查询型号 id",actual:"数量或唯一性不符");
   var items=new List<object>();var oversized=new List<Guid>();var remaining=new List<Guid>();var observedAt=DateTime.UtcNow;
   object BatchResult(IEnumerable<object> included,IEnumerable<Guid> pending)=>new{items=included,total=included.Count(),remainingIds=pending,oversizedIds=oversized,observedAt};
   for(var index=0;index<ids.Length;index++)
   {
    var id=ids[index];var read=await ReadProductDetails(db,a,audience,id,sections,(int)page,batch?$"$.ids[{index}]":"$.id");var detail=read.Detail;
    if(batch&&!FitsToolResult(BatchResult([detail],ids.Skip(index+1)))){oversized.Add(id);continue;}
    if(batch&&!FitsToolResult(BatchResult(items.Append(detail),ids.Skip(index+1)))){remaining.AddRange(ids.Skip(index));break;}
    items.Add(detail);RememberSpecifications(guard,id,read.Version,read.Specifications);guard.ProductPrices|=read.Prices;foreach(var image in read.Images)guard.ProductImages[image.Id]=read.Version;foreach(var sku in read.Specifications)if(sku.DisplayImageId is Guid image)guard.ProductImages[image]=read.Version;
   }
   result=batch?BatchResult(items,remaining):items[0];
  }
  if(persist)await db.UpdateAgentGuardAsync(a,conversation,guard);
  return(JsonSerializer.Serialize(result,ContextJson),false);
 }
 static async Task<(object Detail,long Version,bool Prices,IReadOnlyList<ProductSpecification> Specifications,IReadOnlyList<ProductImage> Images)> ReadProductDetails(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,Guid id,IReadOnlySet<string> sections,int page,string path)
 {
   // 只反馈当前授权范围内的查找结果与出错位置，不猜测 ID，也不替换为同名型号。
   var priceVisible=audience.CanAll("product.price.read");var p=await db.ProductAsync(a.CompanyId,id,priceVisible)??throw new ToolArgumentsException(path,expected:"当前授权范围内的型号 UUID；核对 search_products/list_products 的 items.id 或 search_sales_skus 的 productId，不使用 SKU id",actual:id.ToString("D"),code:"product_not_found",context:new{referenceType="product",rejectedId=id});
   var definitions=sections.Contains("parameters")?await db.ParameterDefinitionsAsync(a.CompanyId,p.CategoryId):[];var values=sections.Contains("parameters")?await db.ParameterValuesAsync(a.CompanyId,p.Id):[];
   var allSpecifications=await db.ProductSpecificationsAsync(a.CompanyId,id,priceVisible);var allImages=await db.ProductImagesAsync(a.CompanyId,id);
   var specifications=sections.Contains("specifications")?allSpecifications.Skip((page-1)*20).Take(20).ToArray():allSpecifications.Where(s=>s.IsDefault).ToArray();
   var images=sections.Contains("images")?allImages.Skip((page-1)*20).Take(20).ToArray():[];
   object Section(string name,int? total)=>new{included=sections.Contains(name),total,page,pageSize=20,hasMore=sections.Contains(name)&&page*20<total};
   var parameterRequirements=sections.Contains("parameters")?new{scope="product_model",missing=ProductParameters.MissingRequired(definitions,values).Select(d=>new{definitionId=d.Id,d.Key,d.Label,d.Kind,d.Unit}).ToArray(),guidance="这些是型号共用参数，与 specifications[].values 的 SKU 属性分开。不同 SKU 值不同的属性不能用单个 SKU 的值填写型号参数。缺项不单独阻止创建销售草稿，确认/发出时校验单据参数快照；目录修改不会自动更新已有草稿。"}:null;
   var detail=new{parameterRequirements,availableSections=new[]{"parameters","specifications","images"},sections=new{parameters=Section("parameters",sections.Contains("parameters")?definitions.Count(d=>d.Active):null),specifications=Section("specifications",allSpecifications.Count),images=Section("images",allImages.Count)},specifications=specifications.Select(s=>priceVisible?(object)new{s.Id,s.Code,s.Name,s.BrandId,s.Brand,s.Active,s.IsDefault,s.Version,s.PriceVersion,s.Prices,s.Values,image=SkuImageInfo(s)}:new{s.Id,s.Code,s.Name,s.BrandId,s.Brand,s.Active,s.IsDefault,s.Version,s.Values,image=SkuImageInfo(s)}),observedAt=DateTime.UtcNow,pricingScope="default_sku",priceBasis=priceVisible&&allSpecifications.Any(s=>s.Prices?.Any(t=>t.GrossUnitPrice.HasValue)==true)?"per_tier":"tax_exclusive",currency="CNY",priceStatus=!priceVisible?"restricted":p.DefaultSkuPrices is {Count:>0}?"visible":"unconfigured",defaultSkuPrices=priceVisible?p.DefaultSkuPrices:null,defaultSkuPriceVersion=priceVisible?(long?)p.DefaultSkuPriceVersion:null,product=new{p.Id,p.Code,p.Name,p.Kind,p.CategoryName,p.Tags,p.Unit,p.BrandId,p.Brand,p.Description,p.Active,p.FulfillmentBlocked,p.Version,p.Aliases},images=images.Select(i=>(object)new{i.Id,i.Caption,i.IsCover,i.IsShared,i.SortOrder,i.ContentType,i.Size,i.Sha256,specificationIds=allSpecifications.Where(s=>s.ImageId==i.Id).Select(s=>s.Id)}),parameters=definitions.Where(d=>d.Active).OrderBy(d=>d.SortOrder).ThenBy(d=>d.Id).Skip((page-1)*20).Take(20).Select(d=>{var v=values.SingleOrDefault(v=>v.DefinitionId==d.Id);return new{definitionId=d.Id,d.Key,d.Label,d.Kind,d.Unit,d.Required,number=v?.NumberValue,text=v?.TextValue,boolean=v?.BoolValue};})};
  return(detail,p.Version,priceVisible,specifications,images);
 }
}
