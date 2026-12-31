using MonoFlow.Domain;
namespace MonoFlow.Application;
public partial interface IWorkspace
{
    Task<string> ShipmentSourceTitleAsync(Guid company,string sourceKind,Guid id);
    Task<IReadOnlyList<PrintTemplateOption>> PublishedTemplatesAsync(Guid company,string kind);
    Task<PublishedPrintTemplate?> PublishedTemplateAsync(Guid company,Guid publicationId);
    Task<IReadOnlyList<DocumentOutput>> DocumentOutputsAsync(Guid company,PrintTarget target,int? limit=null,long offset=0);
    Task<DocumentOutput?> DocumentOutputAsync(Guid company,Guid id);
    Task StartDocumentOutputAsync(Actor a,DocumentOutput output,OfficeRenderData data);
    Task<bool> FinishDocumentOutputAsync(Actor a,Guid id,string state,string error,byte[]? office,byte[]? pdf);
    Task<bool> HasRunningDocumentOutputAsync(Guid company,PrintTarget target);
    Task RecoverDocumentOutputsAsync(Actor a,PrintTarget target);
    Task<TemplateFile?> DocumentOutputFileAsync(Guid company,DocumentOutput output,bool pdf,bool contents=true);
    Task LockDocumentOutputsAsync(Guid company,PrintTarget target,int? limit=null,long offset=0);
    Task<IReadOnlySet<Guid>> ReferencedDocumentOutputsAsync(Guid company,Guid[] ids);
    Task RemoveDocumentOutputsAsync(Actor actor,PrintTarget target,ResourceAccess access,IReadOnlyList<DocumentOutput> outputs);
    Task RecordOutputAccessAsync(Actor a,DocumentOutput output,string action);
}
