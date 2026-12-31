using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class DocumentActionService(ICurrentUser current,IUnitOfWork database)
{
    readonly BusinessExecutor run=new(current,database);
    public Task<DocumentActionPreview> PreviewAsync(DocumentActionCommand command)=>run.Write((db,a)=>PreviewWithinAsync(db,a,command));
    public Task<Guid> ExecuteAsync(DocumentActionCommand command)=>run.Write((db,a)=>ExecuteWithinAsync(db,a,command));
    public Task<DocumentActionMaterials> GetMaterialsAsync(DocumentFlowTarget target,string transition)=>run.Query((db,a)=>MaterialsWithinAsync(db,a,target,transition));
    internal static async Task<DocumentActionMaterials> MaterialsWithinAsync(IWorkspace db,Actor a,DocumentFlowTarget target,string transition)
    {
        var subject=await DocumentFlowService.SubjectAsync(db,a,target);var choice=Find(await DocumentFlowService.ViewWithinAsync(db,a,subject.Target),transition);
        IReadOnlyList<DocumentAttachment> files=[];IReadOnlyList<DocumentActionQuantity> lines=[];
        // Contract approval only needs a chosen body when the version carries several bodies or no terms, but
        // the model still needs the candidates: without them it can only guess a file id it must not invent.
        if(choice.RequiredFields.Contains("fileId")||target.Kind=="contract"&&choice.Code=="approve")
        {
            // 批准合同不强制选附件；没有附件权限时仍可按条款批准，不能点了才报无权限。
            var required=choice.RequiredFields.Contains("fileId");
            if(required)subject.Authorization.Require(a,target.Kind+".attachment.read");
            if(required||subject.Authorization.Can(a,target.Kind+".attachment.read"))
                files=(await db.AttachmentsAsync(a.CompanyId,new(target.Kind,target.Id,subject.Target.VersionId),target.Kind!="shipment")).Where(f=>f.RemovedAt is null&&(choice.Code!="sign"||f.Category=="签署件")&&(choice.Code!="approve"||f.Category is "合同正文" or "签署件")).ToArray();
        }
        if(choice.RequiredFields.Contains("quantities"))
        {
            if(target.Kind=="order")lines=(await db.OrderAsync(a.CompanyId,target.Id,false))!.Lines.Select(l=>new DocumentActionQuantity(l.Id,l.ProductCode,l.ProductName,l.Unit,l.RemainingQuantity){SpecificationJson=l.SpecificationJson}).ToArray();
            else{var shipment=(await db.ShipmentAsync(a.CompanyId,target.Id))!;var returned=await db.ReturnedQuantitiesAsync(a.CompanyId,target.Id);lines=shipment.Lines.Select(l=>new DocumentActionQuantity(l.Id,l.ProductCode,l.ProductName,l.Unit,l.Effective-returned.GetValueOrDefault(l.Id)){SpecificationJson=l.SpecificationJson}).ToArray();}
        }
        return new DocumentActionMaterials(files,lines);
    }
    internal static async Task<DocumentActionPreview> PreviewWithinAsync(IWorkspace db,Actor a,DocumentActionCommand c)
    {
        var subject=await DocumentFlowService.SubjectAsync(db,a,new(c.Kind,c.Id));BusinessExecutor.Version(subject.Version,c.Version);
        var view=await DocumentFlowService.ViewWithinAsync(db,a,subject.Target);
        var choice=Find(view,c.Transition);
        var before=subject.Status;var after=choice.Code=="advance"?before:DocumentActionCatalog.Get(c.Kind,choice.Code).After;
        if(after=="same")after=before;
        string evidenceName="",evidenceHash="";
        if(c.FileId is Guid fileId)
        {
            subject.Authorization.Require(a,c.Kind+".attachment.read");var file=await db.AttachmentAsync(a.CompanyId,fileId);
            if(file is null || file.RemovedAt is not null || file.Target.Kind!=c.Kind || file.Target.Id!=c.Id || (subject.Target.VersionId.HasValue&&file.Target.VersionId!=subject.Target.VersionId))throw new RuleViolation("fileId 只能使用本单据详情附件清单中当前版本、未移除的附件，或同一组合内先执行的附件步骤；单独待确认的上传不是附件。签收默认省略 fileId；确需回单时在同一组合内引用附件步骤，或先确认上传、重新读取单据再关联。");
            evidenceName=file.Name;evidenceHash=file.Sha256;
        }
        IReadOnlyList<DocumentActionLine> quantities=[];
        if(choice.RequiredFields.Contains("quantities")){var materials=await MaterialsWithinAsync(db,a,subject.Target,choice.Key);quantities=materials.Lines.Where(l=>c.Quantities.ContainsKey(l.Id)).Select(l=>new DocumentActionLine(l.Code,l.Name,l.Unit,c.Quantities[l.Id]){SpecificationJson=l.SpecificationJson}).ToArray();}
        else if(c.Kind=="shipment"&&choice.Code is "post" or "receive")quantities=(await db.ShipmentAsync(a.CompanyId,c.Id))!.Lines.Select(l=>new DocumentActionLine(l.ProductCode,l.ProductName,l.Unit,l.Effective){SpecificationJson=l.SpecificationJson}).ToArray();
        // Validate through the same actual use cases, inside a rollback-only savepoint.
        await db.PreviewDocumentActionAsync(async()=>await ExecuteWithinAsync(db,a,c));
        long? orderVersion=subject.OrderId is Guid order?(await db.OrderAsync(a.CompanyId,order,false))?.Version:null;
        var loanId=c.Kind=="shipment"?(await db.ShipmentAsync(a.CompanyId,c.Id))?.LoanId:null;
        long? loanVersion=loanId is Guid loan?(await db.LoanAsync(a.CompanyId,loan))?.Version:null;
        return new(c.Kind,c.Id,subject.Number,subject.Version,choice.Code,before,after,c.Note,c.Date,c.FileId,orderVersion,choice.Effect)
        {Title=subject.Title,CustomerName=subject.CustomerName,LoanVersion=loanVersion,OrderId=subject.OrderId,LoanId=loanId,ActionLabel=choice.Label,Transition=choice.Key,DefinitionId=view.Definition.Id,FlowVersion=view.Instance.Version,FromStage=choice.FromLabel,ToStage=choice.ToLabel,EvidenceName=evidenceName,EvidenceHash=evidenceHash,Quantities=quantities};
    }
    static DocumentFlowAvailableAction Find(DocumentFlowView view,string key)
    {
        var matches=view.Actions.Where(t=>t.Key==key||t.Code==key).ToArray();
        if(matches.Length==0 && view.BlockedActions.FirstOrDefault(t=>t.Key==key||t.Code==key) is {} blocked)throw new RuleViolation(blocked.Reason,"state_conflict");
        if(matches.Length!=1)throw new RuleViolation(matches.Length==0?"当前阶段不允许此操作，请重新读取单据。":"同一业务动作有多个流转，请使用返回的具体操作编号。","flow_conflict");return matches[0];
    }
    internal static async Task<Guid> ExecuteWithinAsync(IWorkspace db,Actor a,DocumentActionCommand c)
    {
        var subject=await DocumentFlowService.SubjectAsync(db,a,new(c.Kind,c.Id));
        // Outer receipt makes retries independent of the document's later stage or revision.
        return await BusinessExecutor.Once(db,a,"document.action",c.Key,c,async()=>
        {
            BusinessExecutor.Version(subject.Version,c.Version);
            var view=await DocumentFlowService.ViewWithinAsync(db,a,subject.Target);var choice=Find(view,c.Transition);
            if(c.DefinitionId.HasValue&&c.DefinitionId!=view.Definition.Id || c.FlowVersion.HasValue&&c.FlowVersion!=view.Instance.Version)throw new RuleViolation("流程已变化，请重新核对。","flow_conflict");
            var action=choice.Code;if(choice.RequiredFields.Contains("date")&&c.Date is null)throw new RuleViolation("请明确实际业务日期。");
            if(action=="advance")return await DocumentFlowService.AdvanceWithinAsync(db,a,c with{Transition=choice.Key});
            var sales=new SalesAction(c.Id,c.Version,c.Key,c.Note){FlowTransition=choice.Key};
            var exception=new OrderExceptionCommand(c.Id,c.Version,c.Key,c.Note,c.Checked,c.FileId){FlowTransition=choice.Key};
            return (c.Kind,action) switch{
                ("quotation",_)=>await SalesService.ActWithinAsync(db,a,sales,action),
                ("order","review")=>await SalesService.ReviewOrderWithinAsync(db,a,sales),
                ("order","confirm")=>await SalesService.ConfirmWithinAsync(db,a,sales),
                ("order","close" or "cancel")=>await SalesService.EndOrderWithinAsync(db,a,new(c.Id,c.Version,c.Key,c.Note,c.Checked){FlowTransition=choice.Key},action),
                ("order","reopen")=>await FulfillmentExceptionService.ReopenWithinAsync(db,a,exception),
                ("order","replace")=>await FulfillmentExceptionService.ReplaceWithinAsync(db,a,exception),
                ("order","terminate")=>await FulfillmentExceptionService.TerminateWithinAsync(db,a,new(c.Id,c.Version,c.Key,c.Note,c.Quantities){FlowTransition=choice.Key}),
                ("contract","cancel")=>await ContractService.CancelWithinAsync(db,a,sales),
                ("contract","terminate")=>await FulfillmentExceptionService.TerminateContractWithinAsync(db,a,exception),
                ("contract",_)=>await ContractService.ActWithinAsync(db,a,new(c.Id,c.Version,c.Key,c.Date,c.FileId){FlowTransition=choice.Key,SettlementChecked=c.Checked},action),
                ("shipment","correct")=>await ShipmentService.CorrectWithinAsync(db,a,new(c.Id,c.Version,c.Key,c.Note,c.Checked,c.Quantities){FlowTransition=choice.Key}),
                ("shipment","return")=>await FulfillmentExceptionService.ReturnWithinAsync(db,a,new(c.Id,c.Version,c.Key,c.Date??throw new RuleViolation("请填写实际退回日期。"),c.Note,c.Quantities){FlowTransition=choice.Key}),
                ("shipment",_)=>await ShipmentService.ActWithinAsync(db,a,new(c.Id,c.Version,c.Key,c.Date??BusinessDate.Today,c.Note,c.FileId){FlowTransition=choice.Key},action),
                _=>throw new RuleViolation("业务动作无效。")};
        });
    }
}
