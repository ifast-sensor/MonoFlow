using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
    // Called after shipment/source authorization. Read names only, never commercial amounts or terms.
    public async Task<string> ShipmentSourceTitleAsync(Guid company,string sourceKind,Guid id)
    {
        if(sourceKind is not("order" or "loan"))throw new RuleViolation("发货来源无效。");
        return (await ShipmentTitlesAsync(company,sourceKind,[id])).GetValueOrDefault(id)??throw new RuleViolation("发货来源不存在或不可访问。");
    }
    // Batch only the already-authorized page. Reuse print naming without fetching amounts or one source per row.
    async Task<Dictionary<Guid,string>> ShipmentTitlesAsync(Guid company,string sourceKind,Guid[] ids)
    {
        var (table,items,parent)=sourceKind switch{"order"=>("orders","order_items","order_id"),"loan"=>("loans","loan_items","loan_id"),"direct"=>("shipments","shipment_items","shipment_id"),_=>throw new RuleViolation("发货来源无效。")};
        var title=sourceKind=="order"?"s.title":"''";var kind=sourceKind=="order"?"i.kind":"'goods'";
        var filter=sourceKind=="order"?" AND nullif(btrim(s.title),'') IS NULL":sourceKind=="direct"?" AND i.quantity>coalesce((SELECT sum(c.quantity) FROM shipment_correction_items c WHERE c.company_id=i.company_id AND c.shipment_item_id=i.id),0)":"";
        var rows=await Query<PrintTitleSource>($"SELECT s.id,s.customer_name,{title} AS title,i.product_name,{kind} AS kind,i.position FROM {table} s LEFT JOIN {items} i ON i.company_id=s.company_id AND i.{parent}=s.id{filter} WHERE s.company_id=@company AND s.id=ANY(@ids)",new{company,ids});
        return rows.GroupBy(r=>r.Id).ToDictionary(g=>g.Key,g=>SalesTitles.Resolve(g.First().Title,g.First().CustomerName,g.Select(r=>new SalesLine{ProductName=r.ProductName,Kind=r.Kind,Position=r.Position})));
    }
    sealed class PrintTitleSource{public Guid Id{get;set;}public string Title{get;set;}="";public string CustomerName{get;set;}="";public string ProductName{get;set;}="";public string Kind{get;set;}="";public int Position{get;set;}}
    const string PublishedFrom="FROM print_templates t JOIN print_template_publications p ON p.company_id=t.company_id AND p.id=t.published_id AND t.deleted_at IS NULL JOIN print_template_trials j ON j.company_id=p.company_id AND j.id=p.trial_id AND j.status='ready' JOIN print_template_revisions_read r ON r.company_id=j.company_id AND r.id=j.revision_id";
    const string PublishedSelect="p.id,t.id AS template_id,t.name,t.kind,r.format,r.revision";
    public Task<IReadOnlyList<PrintTemplateOption>> PublishedTemplatesAsync(Guid company,string kind)=>Query<PrintTemplateOption>($"SELECT {PublishedSelect} {PublishedFrom} WHERE t.company_id=@company AND t.kind=@kind ORDER BY t.name,t.id LIMIT 200",new{company,kind});
    public Task<PublishedPrintTemplate?> PublishedTemplateAsync(Guid company,Guid publicationId)=>ReadFile(One<PublishedPrintTemplate>($"SELECT {PublishedSelect},r.id AS revision_id,j.mapping_id,j.source_hash,j.engine,j.converter,m.mapping_json,r.file_id {PublishedFrom} JOIN print_template_mappings m ON m.company_id=j.company_id AND m.id=j.mapping_id AND m.complete WHERE p.company_id=@company AND p.id=@publicationId",new{company,publicationId}));
    const string OutputSelect="id,kind,coalesce(quotation_id,contract_id,shipment_id) AS document_id,coalesce(quotation_version_id,contract_version_id) AS version_id,revision,source_version,publication_id,template_name,template_revision,format,number,source_status,state,error,snapshot_hash,engine,converter,created_at,deadline,office_hash,pdf_hash,coalesce(snapshot_json::jsonb->>'Banner','') AS source_banner,coalesce(snapshot_json::jsonb->'Fields'->>'quotation.title','') AS source_title,(SELECT p.template_id FROM print_template_publications p WHERE p.company_id=document_outputs.company_id AND p.id=document_outputs.publication_id) AS template_id";
    const string OutputTarget="FROM document_outputs WHERE company_id=@company AND kind=@Kind AND coalesce(quotation_id,contract_id,shipment_id)=@Id AND (@Revision::int IS NULL OR revision=@Revision)";
    public Task<bool> HasRunningDocumentOutputAsync(Guid company,PrintTarget target)=>One<bool>($"SELECT EXISTS(SELECT 1 {OutputTarget} AND state='running')",new{company,target.Kind,target.Id,target.Revision});
    public Task<IReadOnlyList<DocumentOutput>> DocumentOutputsAsync(Guid company,PrintTarget target,int? limit=null,long offset=0)=>Query<DocumentOutput>($"SELECT {OutputSelect} {OutputTarget} ORDER BY created_at DESC,id DESC LIMIT @limit OFFSET @offset",new{company,target.Kind,target.Id,target.Revision,limit,offset});
    public Task<DocumentOutput?> DocumentOutputAsync(Guid company,Guid id)=>One<DocumentOutput>($"SELECT {OutputSelect} FROM document_outputs WHERE company_id=@company AND id=@id",new{company,id});
    public async Task StartDocumentOutputAsync(Actor a,DocumentOutput o,OfficeRenderData data)
    {
        await Execute("""
        INSERT INTO document_outputs(id,company_id,kind,quotation_id,quotation_version_id,shipment_id,contract_id,contract_version_id,revision,source_version,publication_id,template_name,template_revision,format,number,source_status,snapshot_json,snapshot_hash,engine,converter,state,deadline,created_by)
        VALUES(@Id,@CompanyId,@Kind,@quote,@quoteVersion,@shipment,@contract,@contractVersion,@Revision,@SourceVersion,@PublicationId,@TemplateName,@TemplateRevision,@Format,@Number,@SourceStatus,@json,@SnapshotHash,@Engine,@Converter,'running',now()+interval '90 seconds',@by)
        """,new{o.Id,a.CompanyId,o.Kind,quote=o.Kind=="quotation"?(Guid?)o.DocumentId:null,quoteVersion=o.Kind=="quotation"?o.VersionId:null,contract=o.Kind=="contract"?(Guid?)o.DocumentId:null,contractVersion=o.Kind=="contract"?o.VersionId:null,shipment=o.Kind=="shipment"?(Guid?)o.DocumentId:null,o.Revision,o.SourceVersion,o.PublicationId,o.TemplateName,o.TemplateRevision,o.Format,o.Number,o.SourceStatus,json=JsonSerializer.Serialize(data),o.SnapshotHash,o.Engine,o.Converter,by=a.Id});
        await Audit(a,"document.output.start",o.DocumentId,JsonSerializer.Serialize(new{output=o.Id}));
    }
    public async Task<bool> FinishDocumentOutputAsync(Actor a,Guid id,string state,string error,byte[]? office,byte[]? pdf)
    {
        var output=await DocumentOutputAsync(a.CompanyId,id);if(output is null||output.State!="running"||output.Deadline<=DateTime.UtcNow)return false;
        Guid? officeFile=null;var officeHash="";
        if(office is not null){officeHash=Convert.ToHexString(SHA256.HashData(office));officeFile=await fileService.UploadAsync(a,output.Number+"."+output.Format,OfficeContentType(output.Format),office,officeHash);}
        Guid? pdfFile=null;var pdfHash="";
        // The PDF carrier is an extra file on the same output row; the ready CHECK only requires the Office one.
        if(pdf is not null){pdfHash=Convert.ToHexString(SHA256.HashData(pdf));pdfFile=await fileService.UploadAsync(a,output.Number+".pdf","application/pdf",pdf,pdfHash);}
        var rows=await Execute("UPDATE document_outputs SET state=@state,error=@error,office_file_id=@officeFile,pdf_file_id=@pdfFile,office_hash=@officeHash,pdf_hash=@pdfHash,finished_at=now() WHERE company_id=@CompanyId AND id=@id AND state='running' AND deadline>now()",new{a.CompanyId,id,state,error,officeFile,pdfFile,officeHash,pdfHash});
        if(rows>0)await Audit(a,"document.output.finish",id,"单据输出处理完成");return rows>0;
    }
    public Task RecoverDocumentOutputsAsync(Actor a,PrintTarget target)=>Execute("UPDATE document_outputs SET state='failed',error='生成中断或超时，请重试。',finished_at=now() WHERE company_id=@CompanyId AND kind=@Kind AND coalesce(quotation_id,contract_id,shipment_id)=@Id AND state='running' AND deadline<=now()",new{a.CompanyId,target.Kind,target.Id});
    public async Task<TemplateFile?> DocumentOutputFileAsync(Guid company,DocumentOutput output,bool pdf,bool contents=true)
    {
        var fileId=await One<Guid?>($"SELECT {(pdf?"pdf_file_id":"office_file_id")} FROM document_outputs WHERE company_id=@company AND id=@Id AND state='ready'",new{company,output.Id});
        if(fileId is null)return null;byte[] bytes=[];if(contents){await using var stream=await files.OpenReadAsync(fileId.Value);using var content=new MemoryStream();await stream.CopyToAsync(content);bytes=content.ToArray();}
        var title=output.Kind=="quotation"?string.Concat(output.SourceTitle.Where(c=>!char.IsControl(c)&&!"<>:\"/\\|?*".Contains(c))):"";
        if(title.Length>100)title=title[..100];
        return new((title.Length>0?title+"-":"")+output.Number+(output.Revision.HasValue?$"-R{output.Revision}":"")+"."+(pdf?"pdf":output.Format),pdf?"application/pdf":output.Format=="docx"?"application/vnd.openxmlformats-officedocument.wordprocessingml.document":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",bytes,fileId.Value);
    }
    public Task RecordOutputAccessAsync(Actor a,DocumentOutput output,string action)=>Audit(a,"document.output."+action,output.DocumentId,JsonSerializer.Serialize(new{output=output.Id}));

    public async Task LockDocumentOutputsAsync(Guid company,PrintTarget target,int? limit=null,long offset=0)=>_ = await Query<Guid>("SELECT id FROM document_outputs WHERE company_id=@company AND kind=@Kind AND coalesce(quotation_id,contract_id,shipment_id)=@Id AND (@Revision::int IS NULL OR revision=@Revision) ORDER BY id FOR UPDATE",new{company,target.Kind,target.Id,target.Revision});
    public async Task<IReadOnlySet<Guid>> ReferencedDocumentOutputsAsync(Guid company,Guid[] ids)
    {
        var referenced=await Query<Guid>("""
            SELECT o.id FROM document_outputs o WHERE o.company_id=@company AND o.id=ANY(@ids) AND (
                EXISTS(SELECT 1 FROM contract_versions v WHERE v.company_id=o.company_id AND
                    (v.body_output_id=o.id OR v.approved_body_pdf_file_id IN(o.office_file_id,o.pdf_file_id)))
                OR EXISTS(SELECT 1 FROM document_attachments f WHERE f.company_id=o.company_id AND f.removed_at IS NULL AND f.file_id IN(o.office_file_id,o.pdf_file_id))
                OR EXISTS(SELECT 1 FROM knowledge_versions f WHERE f.company_id=o.company_id AND f.file_id IN(o.office_file_id,o.pdf_file_id))
                OR EXISTS(SELECT 1 FROM conversation_files f WHERE f.company_id=o.company_id AND f.file_id IN(o.office_file_id,o.pdf_file_id))
                OR EXISTS(SELECT 1 FROM agent_artifact_files f WHERE f.company_id=o.company_id AND f.file_id IN(o.office_file_id,o.pdf_file_id))
                OR EXISTS(SELECT 1 FROM agent_proposals p WHERE p.company_id=o.company_id AND p.kind='contract' AND p.operation='body_output'
                    AND p.state='pending' AND p.expires_at>now() AND p.payload_json::jsonb->>'OutputId'=o.id::text))
            """,new{company,ids});return referenced.ToHashSet();
    }
    public async Task RemoveDocumentOutputsAsync(Actor a,PrintTarget target,ResourceAccess access,IReadOnlyList<DocumentOutput> outputs)
    {
        var ids=outputs.Select(o=>o.Id).ToArray();
        var sourceKind=target.Kind=="shipment"?(await ShipmentAsync(a.CompanyId,target.Id))?.SourceKind:null;
        // Keep a permission-checkable tombstone for Xiaoyi history, while the existing stored-file
        // reference trigger and retention cleanup handle the physical files after their grace period.
        await Audit(a,target.Kind+".output.cleanup",target.Id,JsonSerializer.Serialize(new{kind=target.Kind,revision=target.Revision,sourceKind,
            access=DeletedAccess.From(access),
            sources=outputs.Select(o=>new DeletedSourceRef("output",o.Id,target.Kind!="shipment")),
            outputs=outputs.Select(o=>new{o.Id,o.Number,o.Format,o.CreatedAt,o.SourceVersion,o.OfficeHash,o.PdfHash})}));
        var removed=await Execute("DELETE FROM document_outputs WHERE company_id=@CompanyId AND id=ANY(@ids)",new{a.CompanyId,ids});
        if(removed!=ids.Length)throw new RuleViolation("历史输出已变化，请重新检查。");
    }
}
