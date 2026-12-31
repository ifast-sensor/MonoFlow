using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
    static JsonNode PriceTiersSchema()=>JsonNode.Parse("""
    {"type":"array","minItems":0,"maxItems":100,"items":{"type":"object","additionalProperties":false,"properties":{"minimum":{"type":"number","minimum":0.01,"maximum":999999999999},"maximum":{"type":["number","null"],"minimum":0.01,"maximum":999999999999},"unitPrice":{"type":["number","null"],"minimum":0,"maximum":999999999999,"description":"未税单价，最多六位小数；含税定价时填 null，并填写 grossUnitPrice 与 taxRate。只填一种价格，不自行除税。"},"grossUnitPrice":{"type":["number","null"],"minimum":0,"maximum":999999999999,"description":"含税原价，最多六位小数；填写时 unitPrice=null ；taxRate 可指定，默认实物 13%、服务 6%。省略/null 保持未税定价，历史价格不可直接改标签。"},"taxRate":{"type":["number","null"],"minimum":0,"maximum":100,"description":"税率百分比，最多两位小数，例如 13；含税定价省略/null 默认实物 13%、服务 6%；有其他约定填写具体税率，0 表示明确零税率。未税价可选。"}},"required":["minimum","unitPrice"]}}

    """)!;
    static List<PriceTier> ReadPriceTiers(JsonElement rows,string path,string kind)
    {
        var result=new List<PriceTier>();var i=0;
        foreach(var row in rows.EnumerateArray()){
            var at=path+"["+i+++"]";var gross=ReadGrossUnitPrice(row,at);var net=ReadNumber(row.GetProperty("unitPrice"),at+".unitPrice",true);
            var rate=row.TryGetProperty("taxRate",out var tax)?ReadNumber(tax,at+".taxRate",true):null;
            if(gross is null&&net is null)throw new ToolArgumentsException(at+".unitPrice",expected:"提供 unitPrice 或 grossUnitPrice 中的一种价格；未定价使用空价目数组");
            if(gross.HasValue&&rate is null)rate=ProductKinds.DefaultTaxRate(kind);
            result.Add(new(){Minimum=ReadNumber(row.GetProperty("minimum"),at+".minimum"),Maximum=row.TryGetProperty("maximum",out var max)?ReadNumber(max,at+".maximum",true):null,UnitPrice=net??0,GrossUnitPrice=gross,TaxRate=rate});
        }
        return TierPricing.Normalize(result);
    }
    static JsonNode SpecificationValuesSchema()=>JsonNode.Parse("""
    {"type":"array","minItems":0,"maxItems":30,"items":{"type":"object","additionalProperties":false,"properties":{"name":{"type":"string","description":"属性名，例如长度、接插件"},"number":{"type":["number","null"]},"text":{"type":["string","null"]},"unit":{"type":"string","description":"数值单位，例如 m；无单位为空字符串。number 与 text 仅填一个，另一个为 null"}},"required":["name","number","text","unit"]}}
    """)!;
    static void AddCommercialLineSchema(JsonNode properties)
    {
        properties["description"]=JsonSerializer.SerializeToNode(new{type="string",maxLength=2000,description="本行交付内容或服务范围、成果、验收约定。可注明本行包含的名称、规格和数量，说明文字不另计价。新增省略为空；修改省略保留，空字符串清空。类型来自所选目录项，不由文字推断。"});
        properties["groupName"]=JsonSerializer.SerializeToNode(new{type="string",maxLength=80,description="可选的单据自定义展示分组；与目录类型、分类独立。实物和服务模板可直接按 kind 筛选，无需为了模板标题填写 groupName。新增省略为未分组；修改省略保留原值，空字符串取消分组。"});
        properties["specificationId"]=JsonNode.Parse("""{"type":["string","null"],"description":"search_sales_skus 或型号详情返回的基础 SKU id；可同时给 customSpecifications 定制本单属性。修改省略保留，null 清除基础 SKU"}""");
        properties["customSpecifications"]=CustomSpecificationsSchema();
    }
    static JsonNode CustomSpecificationsSchema()
    {
        var values=SpecificationValuesSchema();values["type"]=new JsonArray("array","null");values["minItems"]=1;
        values["description"]="本行特制的规格属性。有基础 SKU 时按属性名覆盖（沿用已查询的属性名），其余属性保留，不创建或修改目录 SKU。例：长度 8 m，quantity=2 表示 2 根；不同长度分行。修改省略保留，null 取消定制并恢复基础规格。";
        return values;
    }
    static void AddSpecificationTools(Actor a,List<AgentTool> tools)
    {
        if(!new[]{"product.view","product.write","product.price.read","product.price.write"}.All(a.Has))return;
        var schema=JsonNode.Parse("""
        {"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","format":"uuid","description":"所属产品（型号）的 id：search_sales_skus 返回的 productId，或 get_product/get_products 返回的 product.id"},"specifications":{"type":"array","description":"同一产品下要变更的 SKU；已有项只填 id 和变更字段，省略字段和未列出的 SKU 均保留","minItems":1,"maxItems":100,"items":{"type":"object","additionalProperties":false,"properties":{"id":{"type":["string","null"],"description":"该产品下的 SKU id：search_sales_skus 返回的 id，或型号详情 specifications[].id；新增 SKU 填 null"},"code":{"type":"string","maxLength":60,"pattern":"^[A-Za-z0-9][A-Za-z0-9._/-]*$","description":"SKU 销售编码；只允许字母、数字、点、下划线、斜线和短横线，最多 60 字符，服务端统一转大写；中文原文放 name 或别名"},"name":{"type":"string"},"brandId":{"type":["string","null"],"description":"可选厂商／品牌 id：型号详情 specifications[].brandId 或品牌列表；null 或省略沿用产品默认品牌"},"active":{"type":"boolean"},"isDefault":{"type":"boolean"},"prices":{}},"required":["id"]}}},"required":["id","specifications"]}
        """)!;schema["properties"]!["specifications"]!["items"]!["properties"]!["values"]=SpecificationValuesSchema();schema["properties"]!["specifications"]!["items"]!["properties"]!["prices"]=PriceTiersSchema();
        tools.Add(new("prepare_product_specifications","准备同一产品（型号）下的标准销售规格（SKU）新增或更新。目标规格及版本来自 search_sales_skus，或 get_product/get_products 的 sections=[specifications] 分页结果。新增项的 code 与 name 按该型号现有 SKU 的前缀、分段与写法续排，不复用已有编码；用户给出的型号编码写入 code，但编码只允许字母、数字、点、下划线、斜线和短横线，服务端统一转大写，原文含中文或其他不允许字符时把原文放 name 或别名。已有项使用真实 id，仅提交要修改的字段，省略字段保留；也可提交全部字段整体更新。新增 id=null，必须填写 code、name、active、isDefault、prices、values；未列出的规格保留，停用用 active=false；默认规格不可停用，可先把另一项 isDefault=true。prices 为该 SKU 独立的完整阶梯价；含税原价使用 grossUnitPrice + taxRate，未税价使用 unitPrice，首档 minimum 可为任意正数（最多两位小数），各档数量递增；固定价仅一档，空数组表示未定价。maximum 为该档数量上限，null 或省略表示延伸至下一档或不限；数量低于首档或超出所有档位需询价。不同 SKU 分别按明细数量匹配，不自动合并。含税价由系统保留原价并换算未税价，税率默认实物 13%、服务 6%，允许明确覆盖；运费需明确处理；合同成交价不能自动推广为通用价目。新增规格可供后续单据引用。",JsonSerializer.SerializeToElement(schema)));
    }
    static async Task<JsonNode> NormalizeSpecifications(IWorkspace db,Actor actor,JsonNode rows,Guid product,AgentGuard guard)
    {
        var current=await db.ProductSpecificationsAsync(actor.CompanyId,product,true);
        var kind=(await db.ProductAsync(actor.CompanyId,product,false))!.Kind;
        var result=new List<ProductSpecification>();var rowIndex=0;
        foreach(var row in rows.AsArray()){
            var r=row!.AsObject();var path=$"$.specifications[{rowIndex++}]";var element=JsonSerializer.SerializeToElement(r);
            var id=element.TryGetProperty("id",out var idValue)?ReadOptionalId(idValue,path+".id"):null;
            ProductSpecification updated;
            if(id is Guid existing){
                var old=current.SingleOrDefault(s=>s.Id==existing)??throw new ToolArgumentsException(path+".id",expected:"当前型号下已查询的 SKU id；核对 search_sales_skus 的 id 及 productId，或型号详情 specifications[].id",actual:existing.ToString("D"),code:"reference_not_in_results",context:new{referenceType="sku",productId=product,rejectedId=existing});
                var version=ObservedSpecificationVersion(guard,product,existing);BusinessExecutor.Version(old.Version,version);
                if(r.Count==1)throw new ToolArgumentsException(path,expected:"至少一个需要修改的字段",actual:"只提交了 id");
                updated=JsonSerializer.Deserialize<ProductSpecification>(JsonSerializer.Serialize(old,ContextJson),ContextJson)!;
                updated.Version=version;
            }else{
                CheckObjectAt(element,path,"id","code","name","active","isDefault","prices","values");
                updated=new(){ProductId=product};
            }
            foreach(var field in r.Where(f=>f.Key!="id")){
                var property=typeof(ProductSpecification).GetProperties().Single(p=>JsonNamingPolicy.CamelCase.ConvertName(p.Name)==field.Key);
                property.SetValue(updated,field.Key=="prices"?ReadPriceTiers(JsonSerializer.SerializeToElement(field.Value),path+".prices",kind):field.Value!.Deserialize(property.PropertyType,ContextJson));
            }
            result.Add(updated);
        }
        return JsonSerializer.SerializeToNode(result,ContextJson)!;
    }
    static void ReadCommercialLineOptions(JsonElement line,QuoteLineInput input,AgentGuard guard)
    {
        if(line.TryGetProperty("description",out var description))input.Description=ReadText(description,"$.lines[].description").Trim();
        if(line.TryGetProperty("groupName",out var group))input.GroupName=ReadText(group,"$.lines[].groupName").Trim();
        if(line.TryGetProperty("specificationId",out var id))
        {
            var selected=ReadOptionalId(id,"$.lines[].specificationId");
            input.SpecificationVersion=selected is Guid specification?(input.SpecificationId==selected&&input.SpecificationVersion.HasValue?input.SpecificationVersion:ObservedSpecificationVersion(guard,input.ProductId,specification)):null;
            if(input.SpecificationId!=selected)input.CustomSpecifications=null;
            input.SpecificationId=selected;
        }
        if(line.TryGetProperty("customSpecifications",out var values))input.CustomSpecifications=ReadCustomSpecifications(values,"$.lines[].customSpecifications");
    }
    // 商务行和直接发货共用定制属性解析，错误定位与属性规则保持一致。
    static List<SpecificationValue>? ReadCustomSpecifications(JsonElement values,string path)
    {
        if(values.ValueKind==JsonValueKind.Null)return null;
        if(values.ValueKind!=JsonValueKind.Array)throw ArgumentError(path,"定制规格数组；取消定制用 JSON null",values);
        var custom=new List<SpecificationValue>();var index=0;
        foreach(var item in values.EnumerateArray())
        {
            var at=$"{path}[{index++}]";
            if(item.ValueKind!=JsonValueKind.Object)throw ArgumentError(at,"包含 name、number、text、unit 的定制规格对象",item);
            CheckFields(item,at,[],["name","number","text","unit"]);
            custom.Add(new SpecificationValue{Name=item.TryGetProperty("name",out var name)?ReadText(name,at+".name"):"",Number=item.TryGetProperty("number",out var number)&&number.ValueKind!=JsonValueKind.Null?ReadNumber(number,at+".number"):(decimal?)null,Text=item.TryGetProperty("text",out var text)&&text.ValueKind!=JsonValueKind.Null?ReadText(text,at+".text"):null,Unit=item.TryGetProperty("unit",out var unit)?ReadText(unit,at+".unit"):""});
        }
        SpecificationValue.Validate(custom);return custom;
    }
}
