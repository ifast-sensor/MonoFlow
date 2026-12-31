using System.Globalization;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
// 复用单据读取与鉴权生成留档输出；生成文件不推进业务状态，Office 模板与固定版式 PDF 分别渲染。
public sealed class DocumentPrintService(ICurrentUser current,IUnitOfWork database,IOfficeTemplateRenderer renderer,IDocumentPdfRenderer? pdfs=null)
{
    readonly BusinessExecutor run=new(current,database);
    static string Hash(object value)=>BusinessExecutor.Fingerprint(value);
    static string Money(decimal? value)=>value?.ToString("0.00####",CultureInfo.InvariantCulture)??throw new RuleViolation("打印所需金额不可读取。");
    static string ProductName(string name,string json){var s=LineSpecification.Read(json);return OfficeRenderData.ProductDescription(name,s.Kind=="none"?"":s.Summary);}
    static void CustomerBankFields(Dictionary<string,string> fields,BillingSnapshot? snapshot)
    {
        fields["customer.account_name"]=snapshot?.AccountName??"";fields["customer.bank_name"]=snapshot?.Bank??"";
        fields["customer.bank_account"]=snapshot?.Account??"";fields["customer.bank_code"]=snapshot?.BankCode??"";
        fields["customer.tax_number"]=snapshot?.TaxNo??"";fields["customer.billing_phone"]=snapshot?.Phone??"";
    }
    static string Qty(decimal value)=>value.ToString("0.##",CultureInfo.InvariantCulture);
    static string Date(DateOnly value)=>value.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    static void Access(Actor a,PrintTarget target,ResourceAuthorization authorization)
    {
        a.Require("template.use");authorization.Require(a,target.Kind+".print");
        if(target.Kind is "quotation" or "contract")authorization.Require(a,target.Kind+".amount.read");
    }
    internal static async Task<DocumentPrintSource> Source(IWorkspace db,Actor a,PrintTarget target)
    {
        target.Validate();a.Require("template.use");
        if(target.Kind=="quotation")
        {
            var q=await db.QuoteAsync(a.CompanyId,target.Id,target.Revision,false)??throw new RuleViolation("报价不存在或不可访问。");Access(a,target,ResourceAuthorization.For("quotation",q.Access));
            q=(await db.QuoteAsync(a.CompanyId,target.Id,q.Revision,true))!;
            var issuer=(await SigningPartyService.ResolveDefaultAsync(db,a.CompanyId))?.Profile??new SigningPartyProfile();
            // document.note is emitted empty because bindings proofread while the code was still offered resolve against
            // this map. A quotation has no document-level note, so the retired field prints the blank it always printed and
            // the only free text a quotation carries stays on quotation.terms.
            var fields=new Dictionary<string,string>{{"company.name",issuer.Name},{"customer.name",q.CustomerName},{"document.number",q.Number},{"document.date",Date(q.Date)},{"document.note",""},{"quotation.title",QuotationPrint.Title(SalesTitles.Resolve(q.Title,q.CustomerName,q.Lines))},{"quotation.contact_name",q.ContactName},{"quotation.contact_phone",q.ContactPhone},{"quotation.contact_email",q.ContactEmail},{"handler.name",q.HandlerName},{"handler.phone",q.HandlerPhone},{"handler.email",q.HandlerEmail},{"quotation.valid_until",q.ValidUntil.HasValue?Date(q.ValidUntil.Value):""},{"quotation.tax_basis",QuotationPrint.TaxBasis(q.Lines)},{"quotation.total",Money(q.Gross)},{"quotation.terms",q.Terms??""},{"party.account_name",issuer.AccountName},{"party.bank_name",issuer.BankName},{"party.bank_account",issuer.BankAccount},{"party.bank_code",issuer.BankCode}};
            fields["quotation.total_label"]=QuotationPrint.TotalLabel(q.Lines);
            CustomerBankFields(fields,q.Billing);fields["document.price_basis"]=q.PriceBasis;fields["document.net_total"]=Money(q.Net);fields["document.tax_total"]=Money(q.Tax);
            var items=q.Lines.Select((l,i)=>new Dictionary<string,string>{{"item.index",(i+1).ToString(CultureInfo.InvariantCulture)},{"item.code",LineSpecification.SalesCode(l.ProductCode,l.SpecificationJson)},{"item.product_code",l.ProductCode},{"item.name",ProductName(l.ProductName,l.SpecificationJson)},{"item.product_name",l.ProductName},{"item.brand",l.Brand},{"item.manufacturer",l.Manufacturer},{"item.brand_manufacturer",OfficeRenderData.BrandManufacturer(l.Brand,l.Manufacturer)},{"item.kind",l.Kind},{"item.description",l.Description},{"item.group_name",l.GroupName},{"item.sku",LineSpecification.Read(l.SpecificationJson).Code},{"item.specification",LineSpecification.Read(l.SpecificationJson).Summary},{"item.quantity",Qty(l.Quantity)},{"item.unit",l.Unit},{"item.unit_price",Money(l.UnitPrice)},{"item.gross_unit_price",Money(l.InclusiveUnitPrice)},{"item.tax_rate",Qty(l.TaxRate??throw new RuleViolation("缺少税率。"))},{"item.net_amount",Money(l.Net)},{"item.tax_amount",Money(l.Tax)},{"item.line_total",Money(l.Gross)}}).ToList();
            return new(new("quotation",q.Id,q.Revision),q.VersionId,q.Version,q.Number,q.Status,new(fields,items,""));
        }
        if(target.Kind=="contract")
        {
            var c=await db.ContractAsync(a.CompanyId,target.Id,target.Revision,false)??throw new RuleViolation("合同不存在或不可访问。");Access(a,target,ResourceAuthorization.For(c));
            if(c.DirectArchive)throw new RuleViolation("历史合同请在附件中预览、打印原件，无需生成模板文件。");
            c=(await db.ContractAsync(a.CompanyId,target.Id,c.Revision,true))!;var p=c.SigningParty??new SigningPartyProfile();
            var fields=new Dictionary<string,string>{{"company.name",p.Name},{"customer.name",c.CustomerName},{"document.number",c.Number},{"document.date",Date(c.Date)},{"document.note",""},
                {"party.name",p.Name},{"party.english_name",p.EnglishName},{"party.tax_number",p.TaxNumber},{"party.address",p.Address},{"party.contact",p.Contact},{"party.phone",p.Phone},{"party.email",p.Email},{"party.legal_representative",p.LegalRepresentative},{"party.signer",p.Signer},{"party.signer_title",p.SignerTitle},{"party.account_name",p.AccountName},{"party.bank_name",p.BankName},{"party.bank_account",p.BankAccount},{"party.bank_code",p.BankCode},
                {"contract.title",c.Title},{"contract.external_number",c.ExternalNumber},{"contract.order_number",c.OrderNumber},{"contract.customer_address",c.Billing?.Address??""},{"contract.contact_name",c.ContactName},{"contract.contact_phone",c.ContactPhone},{"contract.contact_email",c.ContactEmail},{"handler.name",c.HandlerName},{"handler.phone",c.HandlerPhone},{"handler.email",c.HandlerEmail},{"contract.counterparty_signer",c.CounterpartySigner},{"contract.counterparty_signer_title",c.CounterpartySignerTitle},{"contract.effective_from",c.EffectiveFrom.HasValue?Date(c.EffectiveFrom.Value):""},{"contract.effective_to",c.EffectiveTo.HasValue?Date(c.EffectiveTo.Value):""},{"contract.total",c.IndependentDraft&&c.Amount is null?"":Money(c.Amount)},{"contract.terms",c.Terms??""},
                {"contract.payments",string.Join("\n",c.Payments.Select(x=>$"{x.Position}. {x.Label} · {x.Trigger}"+(x.DueDate.HasValue?$" · {Date(x.DueDate.Value)}":"")+(x.Percentage.HasValue?$" · {x.Percentage.Value.ToString("0.######",CultureInfo.InvariantCulture)}%":"")+$" · CNY {Money(x.Amount)}"))},
                {"contract.tax_basis","CNY · 单价为折扣前价格，按字段区分含税与未税；行金额含税，合同约定总额独立保存"}};
            CustomerBankFields(fields,c.Billing);fields["document.price_basis"]=c.Lines.Any(l=>l.GrossUnitPrice.HasValue)?PricingCalculator.Inclusive:PricingCalculator.Exclusive;fields["document.net_total"]=Money(c.Lines.Sum(l=>l.Net));fields["document.tax_total"]=Money(c.Lines.Sum(l=>l.Tax));
            var contractRows=c.Lines.Select((l,i)=>new Dictionary<string,string>{{"item.index",(i+1).ToString(CultureInfo.InvariantCulture)},{"item.code",LineSpecification.SalesCode(l.ProductCode,l.SpecificationJson)},{"item.product_code",l.ProductCode},{"item.name",ProductName(l.ProductName,l.SpecificationJson)},{"item.product_name",l.ProductName},{"item.brand",l.Brand},{"item.manufacturer",l.Manufacturer},{"item.brand_manufacturer",OfficeRenderData.BrandManufacturer(l.Brand,l.Manufacturer)},{"item.kind",l.Kind},{"item.description",l.Description},{"item.group_name",l.GroupName},{"item.sku",LineSpecification.Read(l.SpecificationJson).Code},{"item.specification",LineSpecification.Read(l.SpecificationJson).Summary},{"item.quantity",Qty(l.Quantity)},{"item.unit",l.Unit},{"item.unit_price",Money(l.UnitPrice)},{"item.gross_unit_price",Money(l.InclusiveUnitPrice)},{"item.tax_rate",Qty(l.TaxRate??throw new RuleViolation("缺少税率。"))},{"item.net_amount",Money(l.Net)},{"item.tax_amount",Money(l.Tax)},{"item.line_total",Money(l.Gross)}}).ToList();
            if(c.IndependentDraft)
            {
                // 租赁物件没有销售计价，不能把内部占位零值打印成免费设备或零税率。
                fields["contract.tax_basis"]="租金以合同约定总额及付款安排为准；设备清单不表示设备售价。";
                fields["document.net_total"]=fields["document.tax_total"]=fields["document.price_basis"]="";
                foreach(var row in contractRows)
                    foreach(var field in new[]{"item.unit_price","item.gross_unit_price","item.tax_rate","item.net_amount","item.tax_amount","item.line_total"})row[field]="";
            }
            return new(new("contract",c.Id,c.Revision),c.VersionId,c.Version,c.Number,c.Status,new(fields,contractRows,""));
        }
        var s=await db.ShipmentAsync(a.CompanyId,target.Id)??throw new RuleViolation("发货单不存在或不可访问。");Access(a,target,ResourceAuthorization.For(s));
        var title=s.OrderId is {} orderId?await db.ShipmentSourceTitleAsync(a.CompanyId,"order",orderId)
            :s.LoanId is {} loanId?await db.ShipmentSourceTitleAsync(a.CompanyId,"loan",loanId)
            :SalesTitles.Create(s.CustomerName,s.Lines.Where(l=>l.Effective>0).Select(l=>new SalesLine{ProductName=l.ProductName,Position=l.Position,Kind=ProductKinds.Goods}));
        // Shipment rows and recipient snapshots have no monetary columns; do not load the commercial order. The saved
        // line snapshot carries no product kind or delivery description either, which is why those two codes are not
        // offered for a shipment template.
        var data=new Dictionary<string,string>{{"company.name",await SigningPartyService.ResolveIssuerNameAsync(db,a.CompanyId)},{"customer.name",s.CustomerName},{"document.number",s.Number},{"document.date",Date(s.ShippedDate??s.Date)},{"document.note",s.Lines.Any(l=>l.Corrected>0)?"本单按冲正后的本批有效数量打印。":""},{"shipment.source_type",ShipmentPurposes.SourceLabel(s.SourceKind)},{"shipment.source_number",s.OrderId is not null?s.OrderNumber:s.LoanNumber},{"shipment.purpose",ShipmentPurposes.Label(s.Purpose)},{"shipment.loan_number",s.LoanNumber},{"shipment.order_number",s.OrderNumber},{"shipment.address",s.Address},{"shipment.recipient",s.Recipient},{"shipment.phone",s.Phone},{"shipment.signature","签收人：________  日期：________"},{"shipment.tracking",s.TrackingNo}};
        data["shipment.order_title"]=s.OrderId.HasValue?title:"";
        data["shipment.title"]=s.FormatBusinessTitle(title);
        var combined=s.OrderIds().Length>1;
        var rows=s.Lines.Where(l=>l.Effective>0).OrderBy(l=>l.OrderId!=s.OrderId).ThenBy(l=>l.OrderNumber).ThenBy(l=>l.Position).Select((l,i)=>new Dictionary<string,string>{{"item.index",(i+1).ToString(CultureInfo.InvariantCulture)},{"item.code",LineSpecification.SalesCode(l.ProductCode,l.SpecificationJson)},{"item.product_code",l.ProductCode},{"item.name",(combined?l.OrderNumber+" · ":"")+ProductName(l.ProductName,l.SpecificationJson)},{"item.order_number",l.OrderNumber},{"item.product_name",l.ProductName},{"item.brand",l.Brand},{"item.manufacturer",l.Manufacturer},{"item.brand_manufacturer",OfficeRenderData.BrandManufacturer(l.Brand,l.Manufacturer)},{"item.group_name",l.GroupName},{"item.sku",LineSpecification.Read(l.SpecificationJson).Code},{"item.specification",LineSpecification.Read(l.SpecificationJson).Summary},{"item.quantity",Qty(l.Effective)},{"item.unit",l.Unit},{"item.serial_numbers",string.Join("、",l.Serials.Select(x=>x.Serial).Where(x=>!string.IsNullOrWhiteSpace(x)))}}).ToList();
        return new(target,null,s.Version,s.Number,s.Status,new(data,rows,""));
    }
    public Task<IReadOnlyList<PrintTemplateOption>> TemplatesAsync(string kind)=>run.Read((db,a)=>{if(!a.Has("template.use")&&!a.Has("template.manage"))a.Require("template.use");_=TemplateFields.For(kind);return db.PublishedTemplatesAsync(a.CompanyId,kind);});
    public Task<PrintWorkspace> GetAsync(PrintTarget target,string language="zh-CN",int? outputPage=null)=>run.Read((db,a)=>GetWithinAsync(db,a,target,language,outputPage));
    internal static async Task<PrintWorkspace> GetWithinAsync(IWorkspace db,Actor a,PrintTarget target,string language,int? outputPage=null)
    {
        var source=await Source(db,a,target);var templates=await db.PublishedTemplatesAsync(a.CompanyId,target.Kind);const int pageSize=25;
        if(outputPage is <1)throw new RuleViolation("页码须大于零。");
        var outputs=await db.DocumentOutputsAsync(a.CompanyId,source.Target,outputPage.HasValue?pageSize+1:null,((long)(outputPage??1)-1)*pageSize);
        var more=outputPage.HasValue&&outputs.Count>pageSize;
        if(more)outputs=outputs.Take(pageSize).ToArray();
        if(language is not("zh-CN" or "en-US"))throw new RuleViolation("输出语言无效。");var rule=await db.TemplateDefaultAsync(a.CompanyId,target.Kind,language);return new(source.Number,source.Version,source.Status,new DocumentOutput{Kind=target.Kind,Revision=source.Target.Revision,SourceStatus=source.Status}.SourceLabel,source.CanGenerate,templates,outputs){NextOutputPage=more?outputPage+1:null,GenerationHint=source.CanGenerate?"":source.GenerationHint,DefaultPublicationId=rule is not null&&templates.Any(t=>t.Id==rule.PublicationId)?rule.PublicationId:null};
    }
    internal static object AgentOptions(PrintTarget target,PrintWorkspace workspace)=>new{target,workspace.Version,workspace.Number,workspace.Status,workspace.CanGenerate,workspace.GenerationHint,workspace.Templates,workspace.DefaultPublicationId,workspace.NextOutputPage,outputs=workspace.Outputs.Select(o=>new{o.Id,o.State,o.Format,o.TemplateName,o.SourceVersion})};
    public Task RecoverAsync(PrintTarget target)=>run.Write(async(db,a)=>{await Source(db,a,target);await db.RecoverDocumentOutputsAsync(a,target);return true;});
    public Task<Guid> GenerateAsync(GenerateDocumentOutput cmd,CancellationToken token=default)=>GenerateAsync(cmd,token,null);
    // Reserve the output and its caller receipt together; render outside the database transaction.
    internal async Task<Guid> GenerateAsync(GenerateDocumentOutput cmd,CancellationToken token,Func<IWorkspace,Actor,Guid,bool,Task>? reserved)
    {
        var start=await run.Write(async(db,a)=>
        {
            var source=await Source(db,a,cmd.Target);if(cmd.Key==Guid.Empty)throw new RuleViolation("缺少提交标识。");
            var existing=await db.SalesResultAsync(a.Id,"document.output",cmd.Key,Hash(cmd));
            if(existing.HasValue){if(reserved is not null)await reserved(db,a,existing.Value,true);var previous=await db.DocumentOutputAsync(a.CompanyId,existing.Value)??throw new RuleViolation("这份历史输出已清理，请重新生成。");return(Output:previous,Template:(PublishedPrintTemplate?)null,Source:(DocumentPrintSource?)null,Company:a.CompanyId);}
            BusinessExecutor.Version(source.Version,cmd.Version);if(!source.CanGenerate)throw new RuleViolation(source.GenerationHint);
            var template=await db.PublishedTemplateAsync(a.CompanyId,cmd.PublicationId)??throw new RuleViolation("模板已停用或已更新，请重新选择。");
            if(template.Kind!=cmd.Target.Kind)throw new RuleViolation("模板类型不匹配。");
            if(!renderer.Supports(template.Engine))throw new RuleViolation("模板的生成引擎已变化，请模板管理员重新试打并发布。");
            await db.RecoverDocumentOutputsAsync(a,source.Target);
            if(await db.HasRunningDocumentOutputAsync(a.CompanyId,source.Target))throw new RuleViolation("此单据已有输出正在生成，请刷新查看。");
            var output=new DocumentOutput{Id=Guid.NewGuid(),Kind=source.Target.Kind,DocumentId=source.Target.Id,Revision=source.Target.Revision,VersionId=source.VersionId,SourceVersion=source.Version,PublicationId=template.Id,TemplateName=template.Name,TemplateRevision=template.Revision,Format=template.Format,Number=source.Number,SourceStatus=source.Status,SnapshotHash=Hash(source),Engine=renderer.Engine,Converter=cmd.Pdf&&pdfs is not null?renderer.Engine+"+"+pdfs.Engine:renderer.Engine};
            await db.StartDocumentOutputAsync(a,output,source.Data);await db.RecordSalesResultAsync(a.Id,"document.output",cmd.Key,Hash(cmd),output.Id);
            if(reserved is not null)await reserved(db,a,output.Id,false);
            return(Output:output,Template:(PublishedPrintTemplate?)template,Source:(DocumentPrintSource?)source,Company:a.CompanyId);
        });
        if(start.Source is null||start.Template is null)return start.Output.Id;
        byte[]? office=null,pdf=null;var state="ready";var error="";using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromMinutes(1));
        try
        {
            timeout.Token.ThrowIfCancellationRequested();var mapping=JsonSerializer.Deserialize<TemplateMapping>(start.Template.MappingJson)!;
            office=renderer.Render(start.Template.Format,cmd.Target.Kind,start.Template.Data,mapping,start.Source.Data);timeout.Token.ThrowIfCancellationRequested();
            if(office.Length is <1 or >GeneratedFileLimits.MaximumBytes)throw new RuleViolation("输出文件格式或大小无效。");
            if(cmd.Pdf)
            {
                // The carrier is drawn from the same snapshot the Office file was filled from, and it clears
                // the self-check inside the renderer: a file that fails the check is never stored.
                if(pdfs is null)throw new RuleViolation("当前部署未配置 PDF 载体渲染器。");
                timeout.Token.ThrowIfCancellationRequested();
                pdf=pdfs.Render(cmd.Target.Kind,start.Source);timeout.Token.ThrowIfCancellationRequested();
                if(pdf.Length is <1 or >GeneratedFileLimits.MaximumBytes)throw new RuleViolation("PDF 载体为空或超过大小上限。");
            }
        }
        catch(OperationCanceledException){state="failed";error=token.IsCancellationRequested?"已取消生成，可以重试。":"生成超时，请稍后重试。";}
        catch(RuleViolation ex){state="failed";error=ex.Message;}
        await run.Write(async(db,a)=>
        {
            var source=await Source(db,a,start.Source.Target);if(a.CompanyId!=start.Company)throw new RuleViolation("输出不可访问。");
            if(state=="ready")
            {
                var template=await db.PublishedTemplateAsync(a.CompanyId,start.Output.PublicationId);
                if(Hash(source)!=start.Output.SnapshotHash||template is null||!renderer.Supports(template.Engine)){state="superseded";error="生成期间单据或模板已变化，请重新核对并生成。";}
            }
            await db.FinishDocumentOutputAsync(a,start.Output.Id,state,error,state=="ready"?office:null,state=="ready"?pdf:null);return true;
        });return start.Output.Id;
    }
    internal static async Task<DocumentOutput> ReadOutputWithinAsync(IWorkspace db,Actor a,Guid id)
    {var output=await db.DocumentOutputAsync(a.CompanyId,id)??throw new RuleViolation("输出不存在或不可访问。");await Source(db,a,output.Target);return output;}
    public Task<TemplateFile> DownloadAsync(Guid id,bool pdf,bool preview=false,bool contents=true)=>run.Write(async(db,a)=>
    {
        var output=await db.DocumentOutputAsync(a.CompanyId,id)??throw new RuleViolation("输出不存在或不可访问。");await Source(db,a,output.Target);
        if(output.State!="ready")throw new RuleViolation("输出尚未完成。");
        var file=await db.DocumentOutputFileAsync(a.CompanyId,output,pdf,contents)??throw new RuleViolation("输出不存在。");await db.RecordOutputAccessAsync(a,output,preview?"preview":"download");return file;
    });
    public Task<DocumentOutput> GetOutputAsync(Guid id)=>run.Read(async(db,a)=>{var output=await ReadOutputWithinAsync(db,a,id);if(!output.HasOffice||output.Format is not("docx" or "xlsx"))throw new RuleViolation("打印文件尚未生成完成或格式不支持预览。");return output;});
    public Task RecordPrintAsync(Guid id)=>run.Write(async(db,a)=>{var output=await db.DocumentOutputAsync(a.CompanyId,id)??throw new RuleViolation("输出不存在。");await Source(db,a,output.Target);if(output.State!="ready")throw new RuleViolation("输出尚未完成。");await db.RecordOutputAccessAsync(a,output,"print_requested");return true;});

    public Task<DocumentOutputCleanup> PreviewCleanupAsync(PrintTarget target)=>run.Read((db,a)=>CleanupPlan(db,a,target));
    static async Task<DocumentOutputCleanup> CleanupPlan(IWorkspace db,Actor a,PrintTarget target)
    {
        var source=await Source(db,a,target);var subject=await DocumentFlowService.SubjectAsync(db,a,new(target.Kind,target.Id,source.VersionId));
        subject.Authorization.Require(a,target.Kind+".attachment.remove");
        var outputs=await db.DocumentOutputsAsync(a.CompanyId,source.Target);var referenced=await db.ReferencedDocumentOutputsAsync(a.CompanyId,outputs.Select(o=>o.Id).ToArray());
        var latest=outputs.Where(o=>o.State=="ready").GroupBy(o=>(o.TemplateId,o.Format,o.Revision)).Select(g=>g.OrderByDescending(o=>o.CreatedAt).ThenByDescending(o=>o.Id).First().Id).ToHashSet();
        // Latest outputs are left unselected by default, but only active generation or real references block cleanup.
        return new(source.Target,source.Version,outputs.Select(o=>new DocumentOutputCleanupItem(o,o.State=="running"?"正在生成，暂不清理":referenced.Contains(o.Id)?"正文、凭证或其他资料仍在引用":"",latest.Contains(o.Id))).ToArray());
    }
    public Task<Guid> CleanupAsync(CleanDocumentOutputs cmd)=>run.Write(async(db,a)=>
    {
        cmd.Target.Validate();if(cmd.OutputIds.Length is <1 or >CleanDocumentOutputs.BatchSize||cmd.OutputIds.Distinct().Count()!=cmd.OutputIds.Length)throw new RuleViolation("请选择 1～100 项不重复的历史输出。");
        var source=await Source(db,a,cmd.Target);var subject=await DocumentFlowService.SubjectAsync(db,a,new(cmd.Target.Kind,cmd.Target.Id,source.VersionId));subject.Authorization.Require(a,cmd.Target.Kind+".attachment.remove");
        // Use the source lock order followed by output row locks, like contract body selection.
        if(subject.OrderId is Guid order)await db.LockOrderAsync(a.CompanyId,order);
        await db.LockDocumentOutputsAsync(a.CompanyId,source.Target);
        return await BusinessExecutor.Once(db,a,"document.output.cleanup",cmd.Key,cmd,async()=>
        {
            var plan=await CleanupPlan(db,a,source.Target);BusinessExecutor.Version(plan.Version,cmd.Version);
            var selected=plan.Items.Where(i=>cmd.OutputIds.Contains(i.Output.Id)).ToArray();
            if(selected.Length!=cmd.OutputIds.Length||selected.Any(i=>!i.CanRemove))throw new RuleViolation("历史输出或引用关系已变化，请重新检查清理范围。");
            await db.RemoveDocumentOutputsAsync(a,source.Target,subject.Authorization.Access!,selected.Select(i=>i.Output).ToArray());return source.Target.Id;
        });
    });
}
