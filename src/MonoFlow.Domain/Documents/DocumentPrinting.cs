namespace MonoFlow.Domain;
public record OfficeRenderData(Dictionary<string,string> Fields,List<Dictionary<string,string>> Items,string Banner)
{
    public IReadOnlyDictionary<string,List<Dictionary<string,string>>> Rows(TemplateMapping mapping)
    {
        var loops=mapping.Loops;
        var result=loops.ToDictionary(l=>l.Key,_=>new List<Dictionary<string,string>>());
        foreach(var item in Items){var matches=loops.Where(l=>l.Value.Matches(item)).Select(l=>l.Key).ToArray();
            if(matches.Length!=1)throw new RuleViolation(matches.Length==0?"模板没有对应的明细分组或来源："+item.GetValueOrDefault("item.group_name",item.GetValueOrDefault("item.kind",ProductKinds.Goods))+"。请调整循环来源。":"同一明细匹配多条模板循环行，请调整来源，避免重复输出。");
            result[matches[0]].Add(item);
        }
        return result;
    }
    public static string BrandManufacturer(string brand,string manufacturer)=>string.Join(" / ",new[]{brand.Trim(),manufacturer.Trim()}.Where(s=>s.Length>0).Distinct(StringComparer.OrdinalIgnoreCase));
    public static string ProductDescription(string name,string specification)=>string.IsNullOrWhiteSpace(specification)?name:name+"\n"+specification;
}
public sealed record PrintTarget(string Kind,Guid Id,int? Revision=null)
{
    public static IReadOnlyList<string> SupportedKinds{get;}=Array.AsReadOnly(new[]{"quotation","shipment","contract"});
    public void Validate(){if(!SupportedKinds.Contains(Kind)||Id==Guid.Empty||Revision is <=0||Kind=="shipment"&&Revision.HasValue)throw new RuleViolation("打印单据类型或版本无效。");}
}
// Pdf is an extra immutable carrier of the same figures, not an alternative to the Office file: the Office
// output stays required. It joins the fingerprint, so a re-run with a different choice generates again.
public sealed record GenerateDocumentOutput(PrintTarget Target,long Version,Guid PublicationId,Guid Key){public bool Pdf{get;init;}}
public class PrintTemplateOption
{
    public Guid Id{get;set;} public Guid TemplateId{get;set;} public string Name{get;set;}="";public string Kind{get;set;}="";public string Format{get;set;}="";public int Revision{get;set;}
}
// Server-only template snapshot. The use permission never exposes this type through a UI or file endpoint.
public sealed class PublishedPrintTemplate:PrintTemplateOption,IStoredFileContent
{public Guid FileId{get;set;}
    public Guid RevisionId{get;set;}public Guid MappingId{get;set;}public string SourceHash{get;set;}="";public string Engine{get;set;}="";public string Converter{get;set;}="";
    public string MappingJson{get;set;}="";public byte[] Data{get;set;}=[];
}
public sealed class DocumentOutput
{
    public Guid Id{get;set;}public string Kind{get;set;}="";public Guid DocumentId{get;set;}public int? Revision{get;set;}public Guid? VersionId{get;set;}public long SourceVersion{get;set;}
    public Guid PublicationId{get;set;}public Guid TemplateId{get;set;}public string TemplateName{get;set;}="";public int TemplateRevision{get;set;}public string Format{get;set;}="";public string Number{get;set;}="";
    public string SourceStatus{get;set;}="";public string State{get;set;}="running";public string Error{get;set;}="";public string SnapshotHash{get;set;}="";
    public string Engine{get;set;}="";public string Converter{get;set;}="";public DateTime CreatedAt{get;set;}public DateTime Deadline{get;set;}
    public string OfficeHash{get;set;}="";public string PdfHash{get;set;}="";
    public string SourceBanner{get;set;}="";
    public string SourceTitle{get;set;}="";
    public bool HasLegacyPrintBanner=>SourceBanner.Contains("草稿",StringComparison.Ordinal)||SourceBanner.Contains("未发布",StringComparison.Ordinal)||SourceBanner.Contains("未实际发货",StringComparison.Ordinal);
    public bool HasOffice=>State=="ready"&&OfficeHash.Length>0;
    public bool HasPdf=>State=="ready"&&PdfHash.Length>0;
    public PrintTarget Target=>new(Kind,DocumentId,Revision);
    public static string StateLabel(string state)=>state switch{"running"=>"生成中","ready"=>"已生成","superseded"=>"来源已变化，请重新生成",_=>"生成未完成"};
    public string SourceLabel=>Kind=="contract"?$"R{Revision} · 合同文件":Kind=="quotation"?$"R{Revision} · "+(SourceStatus=="draft"?"报价草稿":"正式报价"):SourceStatus=="draft"?"发货单文件 · 待发货时生成":"发货单文件";
}
public sealed record PrintWorkspace(string Number,long Version,string Status,string SourceLabel,bool CanGenerate,IReadOnlyList<PrintTemplateOption> Templates,IReadOnlyList<DocumentOutput> Outputs){public int? NextOutputPage{get;init;}public Guid? DefaultPublicationId{get;init;}public string GenerationHint{get;init;}="";}
public sealed record DocumentPrintSource(PrintTarget Target,Guid? VersionId,long Version,string Number,string Status,OfficeRenderData Data)
{
    public string GenerationHint=>string.IsNullOrWhiteSpace(Data.Fields.GetValueOrDefault("company.name"))?(Target.Kind=="contract"?"请先选择我方签约主体并保存合同。":"请在业务设置的我方主体中配置默认出具公司。"):"当前状态不生成新文件，已有输出仍可按权限查看。";
    public bool CanGenerate=>!string.IsNullOrWhiteSpace(Data.Fields.GetValueOrDefault("company.name"))&&(Target.Kind=="contract"?(Status is "draft" or "approved" or "signed" or "archived")&&!string.IsNullOrWhiteSpace(Data.Fields.GetValueOrDefault("party.name")):Target.Kind=="quotation"?Status is "draft" or "issued" or "accepted":Status is "draft" or "posted" or "received"&&Data.Items.Count>0);
}

public sealed record DocumentOutputCleanupItem(DocumentOutput Output,string RetainReason,bool IsLatest=false){public bool CanRemove=>RetainReason.Length==0;}
public sealed record DocumentOutputCleanup(PrintTarget Target,long Version,IReadOnlyList<DocumentOutputCleanupItem> Items);
public sealed record CleanDocumentOutputs(PrintTarget Target,long Version,Guid[] OutputIds,Guid Key) { public const int BatchSize=100; }
