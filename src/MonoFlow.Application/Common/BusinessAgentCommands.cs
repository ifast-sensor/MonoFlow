using MonoFlow.Domain;
namespace MonoFlow.Application;

// The service executes in the caller's transaction. Chat supplies the approved proposal key;
// direct clients get a token-scoped key from their requestId.
internal sealed record BusinessAgentCommand<T>(string Name,string ResultKind,string Description,string Permissions,
    Func<IWorkspace,Actor,T,Task<Guid>> Execute);
internal static class BusinessAgentCommands
{
    internal static readonly BusinessAgentCommand<LoanReturnCommand> ReturnLoan = new(
        "return_loan","operation","按台账行登记实际归还数量和日期","loan.view loan.return",LoanService.ReturnWithinAsync);
    internal static readonly BusinessAgentCommand<LoanCloseCommand> CloseLoan = new(
        "close_loan","operation","关闭租借台账并登记原因","loan.view loan.return",LoanService.CloseWithinAsync);
    internal static readonly BusinessAgentCommand<ServiceCompletionCommand> ConfirmServiceCompletion = new(
        "confirm_service_completion","order","登记订单服务行的实际完成数量","order.view order.service.complete",ServiceCompletionService.ConfirmWithinAsync);
    internal static readonly BusinessAgentCommand<ServiceReversalCommand> ReverseServiceCompletion = new(
        "reverse_service_completion","order","冲正已登记的服务履约记录并说明原因","order.view order.service.complete",ServiceCompletionService.ReverseWithinAsync);
    internal static readonly BusinessAgentCommand<KnowledgeScope> SetKnowledgeScope = new(
        "set_knowledge_scope","operation","变更资料适用范围，products 提交完整关联型号","knowledge.view knowledge.write",KnowledgeService.SetScopeWithinAsync);
    internal static readonly BusinessAgentCommand<KnowledgeAccessChange> ChangeKnowledgeAccess = new(
        "change_knowledge_access","operation","调整可见范围，或向客户发布、撤回指定版本","knowledge.view knowledge.write",KnowledgeService.ChangeAccessWithinAsync);
    internal static readonly BusinessAgentCommand<CorrectKnowledge> SaveKnowledgeCorrection = new(
        "save_knowledge_correction","operation","保存资料校对，只修改段落正文","knowledge.view knowledge.write",KnowledgeCorrectionService.SaveWithinAsync);
    internal static readonly BusinessAgentCommand<CommentInput> SaveDocumentComment = new(
        "save_document_comment","operation","新增单据说明或修改自己的评论","document.comment",DocumentCommentService.SaveWithinAsync);
    internal static readonly BusinessAgentCommand<DocumentSharing> ShareDocument = new(
        "share_document","operation","变更单据负责人和协作人员，members 为完整名单","document.share",CollaborationService.ShareWithinAsync);
    internal static readonly BusinessAgentCommand<WorkItemCreate> CreateWorkItem = new(
        "create_work_item","operation","分配商务待办","workitem.assign",CollaborationService.CreateWithinAsync);
    internal static readonly BusinessAgentCommand<WorkItemAction> ActWorkItem = new(
        "act_work_item","operation","完成或取消商务待办，action 填 complete 或 cancel。取消需要分配权限","workitem.assign|workitem.complete",CollaborationService.ActWithinAsync);
    internal static readonly BusinessAgentCommand<DeliveryAssignment> AssignDeliveryMembers = new(
        "assign_delivery_members","operation","替换订单交付经办人完整名单","order.view document.share",ShipmentService.AssignWithinAsync);
    internal static readonly BusinessAgentCommand<ContractOutputSelection> SelectContractBody = new(
        "select_contract_body","contract","将当前合同版本生成的文件选为正文","contract.view contract.write contract.amount.read contract.print template.use",ContractService.UseOutputWithinAsync);
    internal static readonly BusinessAgentCommand<ReceiptAttachment> LinkShipmentReceipt = new(
        "link_shipment_receipt","operation","将现有单据附件关联为签收凭证","shipment.view shipment.attachment.read shipment.receive",AttachmentService.LinkReceiptWithinAsync);
    internal static readonly BusinessAgentCommand<ShipmentAdvanceRelease> ReleaseAdvanceShipment = new(
        "release_advance_shipment","shipment","批准无订单的直接销售发货并记录原因","shipment.view shipment.release",ShipmentService.ReleaseBeforeOrderWithinAsync);
    internal static readonly BusinessAgentCommand<ShipmentOrderLink> LinkShipmentOrder = new(
        "link_shipment_order","shipment","将同一客户的先行发货明细逐行关联到订单","shipment.view shipment.write shipment.confirm",ShipmentService.LinkOrderWithinAsync);
    internal static string? Guidance(string name)=>name switch
    {
        "prepare_loan_return"=>ReturnLoan.Description,
        "prepare_loan_close"=>CloseLoan.Description,
        "prepare_service_completion"=>ConfirmServiceCompletion.Description,
        "prepare_service_reversal"=>ReverseServiceCompletion.Description,
        "prepare_knowledge_scope"=>SetKnowledgeScope.Description,
        "prepare_knowledge_access"=>ChangeKnowledgeAccess.Description,
        "prepare_knowledge_correction"=>SaveKnowledgeCorrection.Description,
        "prepare_document_comment"=>SaveDocumentComment.Description,
        "prepare_sharing"=>ShareDocument.Description,
        "prepare_work_item"=>CreateWorkItem.Description+"。"+ActWorkItem.Description,
        "prepare_contract_body_output"=>SelectContractBody.Description,
        "prepare_attachment_action"=>LinkShipmentReceipt.Description,
        "prepare_shipment_follow_up"=>ReleaseAdvanceShipment.Description+"。"+LinkShipmentOrder.Description,
        _=>null
    };
}
