using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // A proposal is identified by both business kind and operation, including master-data edits.
 sealed record ProposalHandler(Type PreviewType,Func<IWorkspace,Actor,AgentProposal,Task<object>> Preview,Func<IWorkspace,Actor,AgentProposal,Task> Read,Func<IWorkspace,Actor,AgentProposal,bool,Task<Guid>> Save);
 static readonly IReadOnlyDictionary<(string Kind,string Operation),ProposalHandler> ProposalHandlers=BuildProposalHandlers();
 static IReadOnlyDictionary<(string,string),ProposalHandler> BuildProposalHandlers()
 {
  var map=new Dictionary<(string,string),ProposalHandler>();
  void Add<T>(string kind,string operation,Func<IWorkspace,Actor,AgentProposal,Task<object>> preview,Func<IWorkspace,Actor,AgentProposal,Task> read,Func<IWorkspace,Actor,AgentProposal,bool,Task<Guid>> save)=>map.Add((kind,operation),new(typeof(T),preview,read,save));
  Add<AgentMaintenancePreview>("file","rename",FileRenamePreview,ReadFileRename,ConfirmFileRename);
  Add<AgentMaintenancePreview>("knowledge","artifact_import",async(db,a,p)=>await AgentArtifactService.PreviewKnowledgeImportAsync(db,a,p.ConversationId,JsonSerializer.Deserialize<ArtifactKnowledgeInput>(p.PayloadJson)!),ReadArtifactKnowledge,ConfirmArtifactKnowledge);
  foreach(var operation in new[]{"create","update"})Add<AgentMaintenancePreview>("customer_activity",operation,async(db,a,p)=>await CustomerActivityPreview(db,a,JsonSerializer.Deserialize<CustomerActivityDraft>(p.PayloadJson)!),ReadCustomerActivityProposal,ConfirmCustomerActivity);
  Add<AgentMaintenancePreview>("template","update",async(db,a,p)=>await TemplateActionService.Preview(db,a,JsonSerializer.Deserialize<TemplateAction>(p.PayloadJson)!),ReadTemplateAction,ConfirmTemplateAction);
  foreach(var operation in new[]{"service_complete","service_reverse"})Add<AgentMaintenancePreview>("order",operation,async(db,a,p)=>await ServiceWorkPreview(db,a,JsonSerializer.Deserialize<ServiceWorkInput>(p.PayloadJson)!),ReadServiceWork,ConfirmServiceWork);
  foreach(var operation in new[]{"create","update"})Add<AgentSchedulePreview>("automation",operation,async(db,a,p)=>await AgentScheduledTaskService.PrepareWithinAsync(db,a,JsonSerializer.Deserialize<AgentScheduledTaskDraft>(p.PayloadJson)!),ReadScheduleProposal,ConfirmSchedule);
  Add<AgentScheduleActionPreview>("automation","action",async(db,a,p)=>await ScheduleActionPreview(db,a,JsonSerializer.Deserialize<AgentScheduleAction>(p.PayloadJson)!),ReadScheduleProposal,ConfirmSchedule);
  foreach(var operation in new[]{"create","update"})Add<AgentMaintenancePreview>("product_brand",operation,async(db,a,p)=>await ProductBrandPreview(db,a,JsonSerializer.Deserialize<ProductBrand>(p.PayloadJson)!),ReadProductBrandProposal,ConfirmProductBrand);
  Add<ProductCategoryPreview>("category","create",async(db,a,p)=>await ProductCategoryService.PrepareAsync(db,a,JsonSerializer.Deserialize<ProductCategoryDraft>(p.PayloadJson)!),ReadCategoryProposal,ConfirmCategory);
  Add<AgentMaintenancePreview>("category","update",async(db,a,p)=>await CategoryUpdatePreview(db,a,p),ReadCategoryUpdate,ConfirmCategoryUpdate);
  Add<AgentDeletePreview>("deletion","records",async(db,a,p)=>await DeletionPreview(db,a,JsonSerializer.Deserialize<AgentDeletionInput>(p.PayloadJson)!),ReadDeletion,ConfirmDeletion);
  foreach(var operation in new[]{"create","update"})Add<AgentMaintenancePreview>("parameter",operation,async(db,a,p)=>await ParameterDefinitionPreview(db,a,JsonSerializer.Deserialize<AgentParameterInput>(p.PayloadJson)!),ReadParameterDefinition,ConfirmParameterDefinition);
  Add<AgentMaintenancePreview>("product","image",async(db,a,p)=>await ProductImagePreview(db,a,JsonSerializer.Deserialize<AgentProductImageInput>(p.PayloadJson)!),ReadProductImage,ConfirmProductImage);
  Add<AgentMaintenancePreview>("knowledge","scope",async(db,a,p)=>await KnowledgeScopePreview(db,a,JsonSerializer.Deserialize<AgentKnowledgeScopeInput>(p.PayloadJson)!),ReadKnowledgeScope,ConfirmKnowledgeScope);
  Add<AgentMaintenancePreview>("knowledge","version",async(db,a,p)=>await KnowledgeVersionPreview(db,a,JsonSerializer.Deserialize<AgentKnowledgeVersionInput>(p.PayloadJson)!),ReadKnowledgeVersion,ConfirmKnowledgeVersion);
  foreach(var operation in new[]{"retry","index_retry","cancel","remove"})Add<AgentMaintenancePreview>("knowledge",operation,async(db,a,p)=>await KnowledgeActionPreview(db,a,JsonSerializer.Deserialize<AgentKnowledgeActionInput>(p.PayloadJson)!),ReadKnowledgeAction,ConfirmKnowledgeAction);
  foreach(var operation in new[]{"correction_save","correction_submit"})Add<AgentMaintenancePreview>("knowledge",operation,async(db,a,p)=>await KnowledgeCorrectionPreview(db,a,JsonSerializer.Deserialize<AgentCorrectionInput>(p.PayloadJson)!),ReadKnowledgeCorrection,ConfirmKnowledgeCorrection);
  foreach(var operation in new[]{"submit","approve","reject","disable"})Add<AgentMaintenancePreview>("product_alias",operation,async(db,a,p)=>await ProductAliasPreview(db,a,p.Operation,JsonSerializer.Deserialize<ProductAliasInput>(p.PayloadJson)!),ReadProductAliasProposal,ConfirmProductAlias);
  foreach(var operation in new[]{"create","update"})Add<AgentMaintenancePreview>("signing_party",operation,async(db,a,p)=>await SigningPartyPreview(db,a,JsonSerializer.Deserialize<SigningParty>(p.PayloadJson)!),ReadSigningPartyProposal,ConfirmSigningParty);
  foreach(var kind in new[]{"customer","product"}){
   Add<object>(kind,"create",async(db,a,p)=>kind=="customer"?(object)await SalesMasterDataService.PrepareCustomerAsync(db,a,CustomerProposalDraft(p)):await SalesMasterDataService.PrepareProductAsync(db,a,JsonSerializer.Deserialize<SalesProductDraft>(p.PayloadJson)!),CheckMasterDataProposal,ConfirmMasterData);
   map[(kind,"create")]=map[(kind,"create")] with{PreviewType=kind=="customer"?typeof(SalesCustomerPreview):typeof(SalesProductPreview)};
   foreach(var operation in kind=="customer"?new[]{"update"}:new[]{"update","prices","parameters","specifications","specification_delete"})Add<AgentMaintenancePreview>(kind,operation,async(db,a,p)=>await AgentMaintenanceService.Prepare(db,a,p.Kind,p.Operation,JsonSerializer.Deserialize<AgentMaintenanceInput>(p.PayloadJson)!), (db,a,p)=>ReadMaintenance(db,a,p.Kind,p.Operation,JsonSerializer.Deserialize<AgentMaintenanceInput>(p.PayloadJson)!.Id),ConfirmMaintenance);
  }
  foreach(var operation in new[]{"link","unlink"})Add<AgentMaintenancePreview>("knowledge",operation,async(db,a,p)=>await KnowledgeLinkPreview(db,a,JsonSerializer.Deserialize<AgentKnowledgeLinkInput>(p.PayloadJson)!),(db,a,p)=>ReadKnowledgeLink(db,a,p),ConfirmKnowledgeLink);
  foreach(var operation in new[]{"visibility","publish","withdraw"})Add<AgentMaintenancePreview>("knowledge",operation,async(db,a,p)=>await KnowledgeAccessPreview(db,a,JsonSerializer.Deserialize<KnowledgeAccessChange>(p.PayloadJson)!),ReadKnowledgeAccess,ConfirmKnowledgeAccess);
  foreach(var operation in new[]{"import","compose"})Add<KnowledgePublicationPreview>("knowledge",operation,async(db,a,p)=>await ProductDocumentIntake.Preview(db,a,p.ConversationId,JsonSerializer.Deserialize<KnowledgePublicationInput>(p.PayloadJson)!),ReadKnowledgePublication,ConfirmKnowledgePublication);
  Add<AgentQuoteConversionPreview>("quotation","convert",async(db,a,p)=>await ConversionPreview(db,a,JsonSerializer.Deserialize<AgentQuoteConversion>(p.PayloadJson)!),ReadConversion,ConfirmConversion);
  foreach(var kind in new[]{"quotation","order"}){
   Add<AgentQuotePreview>(kind,"create",async(db,a,p)=>await SalesService.PrepareAgentDraftAsync(db,a,p.Kind,CommercialProposalDraft(p)),ReadCommercialCreation,SaveCommercialCreation);
   Add<CommercialUpdatePreview>(kind,"update",async(db,a,p)=>await SalesService.PrepareAgentUpdateAsync(db,a,p.Kind,CommercialProposalDraft(p)),CheckCommercialUpdateProposal,ConfirmCommercialUpdate);
  }
  Add<ContractOutputPreview>("contract","body_output",async(db,a,p)=>await ContractService.PreviewOutputWithinAsync(db,a,JsonSerializer.Deserialize<ContractOutputSelection>(p.PayloadJson)!),CheckContractOutputProposal,ConfirmContractOutput);
  Add<AgentArtifactPreview>("artifact","create",async(db,a,p)=>await AgentArtifactService.PreviewWithinAsync(db,a,JsonSerializer.Deserialize<AgentArtifactDraft>(p.PayloadJson)!),ReadArtifactProposal,ConfirmArtifact);
  Add<AgentMaintenancePreview>("contract","invoice",async(db,a,p)=>await InvoicePreview(db,a,InvoiceInput(p)),(db,a,p)=>ReadInvoice(db,a,InvoiceInput(p)),ConfirmInvoice);
  Add<AgentMaintenancePreview>("order","invoice",async(db,a,p)=>await InvoicePreview(db,a,InvoiceInput(p)),(db,a,p)=>ReadInvoice(db,a,InvoiceInput(p)),ConfirmInvoice);
  Add<AgentMaintenancePreview>("contract","receipt",async(db,a,p)=>await ReceiptPreview(db,a,ReceiptInput(p)),(db,a,p)=>ReadReceipt(db,a,ReceiptInput(p)),ConfirmReceipt);
  Add<AgentMaintenancePreview>("order","receipt",async(db,a,p)=>await ReceiptPreview(db,a,ReceiptInput(p)),(db,a,p)=>ReadReceipt(db,a,ReceiptInput(p)),ConfirmReceipt);
  Add<AgentMaintenancePreview>("contract","archive_import",async(db,a,p)=>await ContractArchivePreview(db,a,p.ConversationId,JsonSerializer.Deserialize<AgentContractArchiveInput>(p.PayloadJson)!),ReadContractArchive,ConfirmContractArchive);
  Add<AgentContractPreview>("contract","create",async(db,a,p)=>await ContractService.PrepareAgentDraftAsync(db,a,JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!),CheckContractProposal,ConfirmContract);
  Add<AgentContractUpdatePreview>("contract","update",async(db,a,p)=>await ContractService.PrepareAgentUpdateAsync(db,a,JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!),CheckContractProposal,ConfirmContractUpdate);
  Add<AgentShipmentPreview>("shipment","create",async(db,a,p)=>await ShipmentService.PrepareAgentDraftAsync(db,a,JsonSerializer.Deserialize<ShipmentDraft>(p.PayloadJson)!),CheckShipmentProposal,ConfirmShipment);
  Add<AgentShipmentUpdatePreview>("shipment","update",async(db,a,p)=>await ShipmentService.PrepareAgentUpdateAsync(db,a,JsonSerializer.Deserialize<ShipmentDraft>(p.PayloadJson)!),CheckShipmentProposal,ConfirmShipmentUpdate);
  Add<AgentLoanPreview>("loan","create",async(db,a,p)=>await LoanService.PrepareCreatePreviewAsync(db,a,JsonSerializer.Deserialize<LoanDraft>(p.PayloadJson)!),CheckLoanProposal,ConfirmLoan);
  Add<AgentLoanPreview>("loan","return",async(db,a,p)=>await LoanService.PrepareReturnPreviewAsync(db,a,JsonSerializer.Deserialize<LoanReturnCommand>(p.PayloadJson)!),CheckLoanProposal,ConfirmLoanReturn);
  Add<AgentLoanPreview>("loan","close",async(db,a,p)=>await LoanService.PrepareClosePreviewAsync(db,a,JsonSerializer.Deserialize<LoanCloseCommand>(p.PayloadJson)!),CheckLoanProposal,ConfirmLoanClose);
  foreach(var kind in new[]{"quotation","order","contract","shipment"}){
   Add<AgentActionPreview>(kind,"action",async(db,a,p)=>await PrepareActionPreview(db,a,JsonSerializer.Deserialize<AgentBusinessAction>(p.PayloadJson)!),CheckActionProposal,ConfirmAction);
   Add<AgentFileAttachmentPreview>(kind,"attachment",async(db,a,p)=>await AttachmentService.PrepareConversationFile(db,a,p.ConversationId,JsonSerializer.Deserialize<AgentFileAttachmentInput>(p.PayloadJson)!),CheckFileAttachmentProposal,ConfirmFileAttachment);
  }
  foreach(var operation in new[]{"assign_members","create_work","complete_work"})Add<AgentMaintenancePreview>("delivery",operation,async(db,a,p)=>await DeliveryPreview(db,a,JsonSerializer.Deserialize<AgentDeliveryInput>(p.PayloadJson)!),ReadDeliveryAction,ConfirmDeliveryAction);
  foreach(var operation in new[]{"create","complete","cancel"})Add<AgentMaintenancePreview>("workitem",operation,async(db,a,p)=>await WorkItemPreview(db,a,JsonSerializer.Deserialize<AgentWorkItemInput>(p.PayloadJson)!),ReadWorkItem,ConfirmWorkItem);
  Add<AgentMaintenancePreview>("customer","share",async(db,a,p)=>await SharingPreview(db,a,JsonSerializer.Deserialize<AgentSharingInput>(p.PayloadJson)!),ReadSharing,ConfirmSharing);
  foreach(var kind in new[]{"quotation","order","contract"}){
   Add<AgentMaintenancePreview>(kind,"share",async(db,a,p)=>await SharingPreview(db,a,JsonSerializer.Deserialize<AgentSharingInput>(p.PayloadJson)!),ReadSharing,ConfirmSharing);
   Add<AgentMaintenancePreview>(kind,"comment",async(db,a,p)=>await CommentPreview(db,a,JsonSerializer.Deserialize<AgentCommentInput>(p.PayloadJson)!),ReadDocumentComment,ConfirmDocumentComment);
   Add<AgentMaintenancePreview>(kind,"attachment_remove",async(db,a,p)=>await AttachmentPreview(db,a,JsonSerializer.Deserialize<AgentAttachmentInput>(p.PayloadJson)!),ReadAttachmentAction,ConfirmAttachmentAction);
  }
  Add<AgentMaintenancePreview>("shipment","attachment_remove",async(db,a,p)=>await AttachmentPreview(db,a,JsonSerializer.Deserialize<AgentAttachmentInput>(p.PayloadJson)!),ReadAttachmentAction,ConfirmAttachmentAction);
  foreach(var kind in new[]{"contract","shipment"})foreach(var operation in new[]{"attachment_replace","attachment_cleanup"})
   Add<AgentMaintenancePreview>(kind,operation,async(db,a,p)=>await AttachmentPreview(db,a,JsonSerializer.Deserialize<AgentAttachmentInput>(p.PayloadJson)!),ReadAttachmentAction,ConfirmAttachmentAction);
  foreach(var operation in new[]{"advance_release","overage_release","order_link"})Add<AgentMaintenancePreview>("shipment",operation,async(db,a,p)=>await ShipmentFollowUpPreview(db,a,JsonSerializer.Deserialize<ShipmentFollowUp>(p.PayloadJson)!),ReadShipmentFollowUp,ConfirmShipmentFollowUp);
  Add<AgentMaintenancePreview>("order","delivery",async(db,a,p)=>await OrderDeliveryPreview(db,a,JsonSerializer.Deserialize<AgentOrderDeliveryInput>(p.PayloadJson)!),ReadOrderDelivery,ConfirmOrderDelivery);
  Add<AgentMaintenancePreview>("shipment","attachment_receipt",async(db,a,p)=>await AttachmentPreview(db,a,JsonSerializer.Deserialize<AgentAttachmentInput>(p.PayloadJson)!),ReadAttachmentAction,ConfirmAttachmentAction);
  foreach(var kind in new[]{"quotation","order"})Add<AgentCopyPreview>(kind,"copy",async(db,a,p)=>await CopyPreview(db,a,JsonSerializer.Deserialize<AgentCopyInput>(p.PayloadJson)!),ReadCopyDocument,ConfirmCopyDocument);
  Add<AgentOperationsPlan>("operations","batch",(_,_,p)=>Task.FromResult<object>(JsonSerializer.Deserialize<AgentOperationsPlan>(p.PreviewJson)!),(db,a,p)=>CheckOperationsProposal(db,a,p),(db,a,p,_)=>ConfirmOperations(db,a,p));return map;
 }
 internal static IEnumerable<Type> RegisteredProposalPreviewTypes=>ProposalHandlers.Values.Select(h=>h.PreviewType).Append(typeof(DocumentCorrectionPreview)).Distinct();
 static ProposalHandler? FindHandler(AgentProposal p)=>IsDocumentCorrection(p)?DocumentCorrectionHandler:ProposalHandlers.GetValueOrDefault((p.Kind,p.Operation));
 public static Type? ProposalPreviewType(AgentProposal p)=>FindHandler(p)?.PreviewType;
 static ProposalHandler Handler(AgentProposal p)=>FindHandler(p)??throw new RuleViolation("提案类型或操作无效。");
 static Task CheckProposalRead(IWorkspace db,Actor a,AgentProposal p)=>Handler(p).Read(db,a,p);
 static async Task ReadKnowledgeLink(IWorkspace db,Actor a,AgentProposal p){a.Require("product.view");await KnowledgeService.Readable(db,a,JsonSerializer.Deserialize<AgentKnowledgeLinkInput>(p.PayloadJson)!.DocumentId);}
 static async Task ReadConversion(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentQuoteConversion>(p.PayloadJson)!;var q=await SalesService.Load(db,a,input.Id,false);ResourceAuthorization.For("quotation",q.Access).Require(a,"quotation.amount.read");
  var access=p.State=="confirmed"&&p.ResultId is Guid id?(await SalesService.Load(db,a,id,true,includeAmounts:false)).Access:DocumentOwners.Access(a,q.OwnerId);
  ResourceAuthorization.For("order",access).Require(a,"order.amount.read");
 }
 static CommercialDraft CommercialProposalDraft(AgentProposal p)=>p.Kind=="quotation"?JsonSerializer.Deserialize<QuoteDraft>(p.PayloadJson)!:JsonSerializer.Deserialize<OrderDraft>(p.PayloadJson)!;
 static Guid CommercialCreationOwner(AgentProposal p)=>CommercialProposalDraft(p).OwnerId??p.ExecutorUserId!.Value;
 static async Task ReadCommercialCreation(IWorkspace db,Actor a,AgentProposal p)
 {
  var access=p.ResultId is Guid id?(await SalesService.Load(db,a,id,p.Kind=="order",includeAmounts:false)).Access:DocumentOwners.Access(a,CommercialCreationOwner(p));
  ResourceAuthorization.For(p.Kind,access).Require(a,p.Kind+".amount.read");
 }
}
