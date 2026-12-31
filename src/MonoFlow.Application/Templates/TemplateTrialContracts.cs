using MonoFlow.Domain;
namespace MonoFlow.Application;
public interface IOfficeTemplateRenderer
{
    string Engine {get;}
    bool Supports(string engine)=>engine==Engine;
    byte[] Render(string format,string kind,byte[] source,TemplateMapping mapping,OfficeRenderData sample);
}
// An uploaded Word template cannot become a faithful PDF offline, so the document lane's PDF is drawn by code
// from the same server-read figures, and every file must clear the same self-check before it is kept.
public interface IDocumentPdfRenderer
{
    string Engine {get;}
    byte[] Render(string kind,DocumentPrintSource source);
}
public partial interface IWorkspace
{
    Task<IReadOnlyList<TemplateTrial>> TemplateTrialsAsync(Guid company,Guid templateId);
    Task<TemplateTrial?> TemplateTrialAsync(Guid company,Guid id);
    Task StartTemplateTrialAsync(Actor a,PrintTemplate template,TemplateTrial trial);
    Task<bool> FinishTemplateTrialAsync(Actor a,TemplateTrial trial,IReadOnlyList<TemplateTrialArtifact> artifacts,string error);
    Task RecoverTemplateTrialsAsync(Actor a,Guid templateId);
    Task CleanTemplateTrialsAsync(Actor a,PrintTemplate template,IReadOnlyList<Guid> trialIds);
    Task<TemplateFile?> TemplateTrialFileAsync(Guid company,Guid artifactId,bool contents=true);
    Task PublishTemplateAsync(Actor a,PrintTemplate template,TemplateTrial trial);
    Task DisableTemplateAsync(Actor a,PrintTemplate template);
}
