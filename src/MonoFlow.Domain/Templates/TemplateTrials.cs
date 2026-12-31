namespace MonoFlow.Domain;
public sealed record TemplateTrialData(string Scenario,Dictionary<string,string> Fields,List<Dictionary<string,string>> Items):OfficeRenderData(Fields,Items,Watermark)
{
    public const string Watermark="测试样张 · 不用于业务";
    public static IReadOnlyList<TemplateTrialData> Samples(string kind,TemplateMapping? mapping=null)=>new[]{Create(kind,"single",1,mapping),Create(kind,"multiple",45,mapping),Create(kind,"long",4,mapping)};
    // The paper, inspector and row picker must use the same sample values, never a source-text fallback.
    public string PreviewValue(string original,TemplateBinding? binding,string pending,TemplateLoop? loop=null)
    {
        var field=binding?.Field??"$review";
        if(field=="$clear")return "";
        if(field=="$review")return string.IsNullOrWhiteSpace(original)?"":pending;
        var values=field.StartsWith("item.",StringComparison.Ordinal)?Items.FirstOrDefault(i=>loop is null||loop.Matches(i))??new():Fields;
        return binding!.Resolve(original,values);
    }
    static TemplateTrialData Create(string kind,string scenario,int count,TemplateMapping? mapping)
    {
        var groups=mapping?.Loops.Values.ToArray()??[];count=Math.Max(count,groups.Length);
        var fields=TemplateFields.For(kind).Where(f=>!f.Code.StartsWith("item.")).ToDictionary(f=>f.Code,f=>f.Required?"测试"+f.Label:"");
        fields["company.name"]="易单测试公司";fields["customer.name"]=scenario=="long"?"测试客户 · "+new string('长',55):"试打客户（虚构）";
        fields["document.number"]="TEST-000001";fields["document.date"]="2026-01-01";fields["document.note"]=scenario=="long"?new string('测',220):"";
        if(kind=="quotation"){fields["quotation.title"]=scenario=="long"?new string('长',80):"整线检测设备（试打）";fields["quotation.contact_name"]="测试采购联系人";fields["quotation.contact_phone"]="13800000000";fields["quotation.contact_email"]="contact@example.test";fields["quotation.tax_basis"]="币种：人民币；金额含13%增值税";fields["quotation.total_label"]="含税合计";fields["quotation.total"]=(count*113m).ToString("F2",System.Globalization.CultureInfo.InvariantCulture);}
        else if(kind=="contract"){fields["company.name"]=fields["party.name"]="试打签约公司（虚构）";fields["contract.title"]="产品销售合同（试打）";fields["contract.total"]=(count*113m).ToString("F2",System.Globalization.CultureInfo.InvariantCulture);fields["contract.payments"]="合同款 · 签署后 · CNY "+fields["contract.total"];fields["party.address"]="测试地址";fields["party.signer"]="测试签署人";fields["contract.terms"]=scenario=="long"?new string('测',220):"";}
        else{fields["shipment.source_type"]=scenario=="single"?"直接发货":scenario=="multiple"?"订单发货":"租借发货";fields["shipment.source_number"]=scenario=="single"?"":scenario=="multiple"?"SO-TEST":"LO-TEST";fields["shipment.purpose"]=scenario=="single"?"送样":scenario=="multiple"?"销售":"租借";fields["shipment.order_number"]=scenario=="multiple"?"SO-TEST":"";fields["shipment.loan_number"]=scenario=="long"?"LO-TEST":"";fields["shipment.phone"]="13900000000";fields["shipment.address"]="测试省测试市测试路 1 号";fields["shipment.recipient"]="测试收货人";fields["shipment.signature"]="签收人：________  日期：________";}
        if(kind is "quotation" or "contract"){fields["handler.name"]="测试经办人";fields["handler.phone"]="13800000001";fields["handler.email"]="handler@example.test";fields["document.net_total"]=(count*100m).ToString("F2",System.Globalization.CultureInfo.InvariantCulture);fields["document.tax_total"]=(count*13m).ToString("F2",System.Globalization.CultureInfo.InvariantCulture);}
        if(kind=="shipment")
        {
            fields["shipment.order_title"]=scenario=="multiple"?"试打客户（虚构） · 整线检测设备采购项目":"";
            fields["shipment.title"]=scenario=="multiple"?fields["shipment.order_title"]:SalesTitles.Create(fields["customer.name"],[new(){ProductName=scenario=="long"?new string('长',60):"测试产品"}])+" · "+fields["shipment.purpose"];
        }
        var items=Enumerable.Range(1,count).Select(i=>
        {
            var service=groups.Length>0&&groups[(i-1)%groups.Length].Source=="service";
            var name=scenario=="long"?"测试产品 "+new string('长',60):$"测试产品 {i:000}";
            if(service)name=name.Replace("测试产品","测试服务");
            var sku=$"TEST-{i:000}-5M";var specification=sku+" · 5米标准款 · 长度：5 m";
            return new Dictionary<string,string>{{"item.group_name",groups.Length==0?"":groups[(i-1)%groups.Length].GroupName},{"item.kind",groups.Length>0&&groups[(i-1)%groups.Length].Source=="service"?ProductKinds.Service:ProductKinds.Goods},{"item.description","测试交付说明"},{"item.index",$"{i}"},{"item.code",sku},{"item.product_code",$"TEST-{i:000}"},{"item.name",OfficeRenderData.ProductDescription(name,specification)},{"item.sku",sku},{"item.specification",specification},{"item.product_name",name},{"item.brand","测试品牌"},{"item.manufacturer","测试制造商"},{"item.brand_manufacturer",OfficeRenderData.BrandManufacturer("测试品牌","测试制造商")},{"item.quantity","1"},{"item.unit",service?"次":"台"},{"item.unit_price","100.00"},{"item.gross_unit_price","113.00"},{"item.tax_rate","13"},{"item.net_amount","100.00"},{"item.tax_amount","13.00"},{"item.line_total","113.00"},{"item.order_number",fields.GetValueOrDefault("shipment.order_number","")},{"item.serial_numbers",$"SN-2026-{i:0000}"}};
        }).ToList();
        return new(scenario,fields,items);
    }
    public static string Label(string scenario)=>scenario switch{"single"=>"单行样张","multiple"=>"多行跨页","long"=>"长文本与空值",_=>scenario};
}
public sealed class TemplateTrial
{
    public Guid Id{get;set;} public Guid TemplateId{get;set;} public Guid RevisionId{get;set;} public Guid MappingId{get;set;}
    public string SourceHash{get;set;}="";public string Engine{get;set;}="";public string Converter{get;set;}="";
    public string Status{get;set;}="running";public string Error{get;set;}="";public DateTime CreatedAt{get;set;}
    public DateTime Deadline{get;set;} public Guid? PublicationId{get;set;}
    public List<TemplateTrialArtifact> Artifacts{get;set;}=[];
    public static IReadOnlyList<TemplateTrial> CleanupCandidates(IReadOnlyList<TemplateTrial> trials,PrintTemplate template)
    {
        var latest=trials.FirstOrDefault()?.Id;
        var acceptance=trials.FirstOrDefault(t=>t.Status=="ready"&&t.RevisionId==template.RevisionId&&t.MappingId==template.MappingId)?.Id;
        return trials.Where(t=>t.Status!="running"&&t.PublicationId is null&&t.Id!=latest&&t.Id!=acceptance).ToArray();
    }
}
public sealed class TemplateTrialArtifact:IStoredFileContent
{public Guid FileId{get;set;}
    public Guid Id{get;set;}=Guid.NewGuid();public string Scenario{get;set;}="";public string Format{get;set;}="";
    public string Sha256{get;set;}="";public long Size{get;set;} public byte[] Data{get;set;}=[];
}
public sealed record TemplateTrialSnapshot(Guid CompanyId,PrintTemplate Template,TemplateTrial Trial,byte[] Source);
public sealed record TemplatePublish(Guid TemplateId,long Version,Guid TrialId,bool LayoutChecked,bool FieldsChecked,bool SamplesCleared);
