using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Web.Components.Agent;

namespace MonoFlow.Web;

internal static class AgentProposalCards
{
 static readonly Dictionary<Type,Type> Components=new(){
  [typeof(DocumentCorrectionPreview)]=typeof(AgentDocumentCorrectionCard),
  [typeof(AgentLoanPreview)]=typeof(AgentLoanProposalCard),
  [typeof(AgentArtifactPreview)]=typeof(AgentArtifactProposalCard),
  [typeof(AgentSchedulePreview)]=typeof(AgentScheduleProposalCard),
  [typeof(AgentScheduleActionPreview)]=typeof(AgentScheduleProposalCard),
  [typeof(KnowledgePublicationPreview)]=typeof(AgentKnowledgePublicationCard),
  [typeof(AgentMaintenancePreview)]=typeof(AgentMaintenanceCard),
  [typeof(AgentQuoteConversionPreview)]=typeof(AgentConversionCard),
  [typeof(ProductCategoryPreview)]=typeof(AgentMasterDataProposalCard),
  [typeof(SalesCustomerPreview)]=typeof(AgentMasterDataProposalCard),
  [typeof(SalesProductPreview)]=typeof(AgentMasterDataProposalCard),
  [typeof(AgentOperationsPlan)]=typeof(AgentOperationsCard),
  [typeof(ContractOutputPreview)]=typeof(AgentContractBodyCard),
  [typeof(AgentFileAttachmentPreview)]=typeof(AgentFileAttachmentCard),
  [typeof(AgentActionPreview)]=typeof(AgentActionCard),
  [typeof(CommercialUpdatePreview)]=typeof(AgentCommercialUpdateCard),
  [typeof(AgentContractUpdatePreview)]=typeof(AgentContractUpdateCard),
  [typeof(AgentContractPreview)]=typeof(AgentContractProposalCard),
  [typeof(AgentShipmentPreview)]=typeof(AgentShipmentProposalCard),
  [typeof(AgentShipmentUpdatePreview)]=typeof(AgentShipmentUpdateCard),
  [typeof(AgentCopyPreview)]=typeof(AgentRecordOperationCard),
  [typeof(AgentDeletePreview)]=typeof(AgentRecordOperationCard),
 };
 internal static Type? Component(Type? preview)=>preview is null?null:Components.GetValueOrDefault(preview);
}
