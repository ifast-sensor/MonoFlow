using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<TemplateDefault?> TemplateDefaultAsync(Guid company,string kind,string language)=>One<TemplateDefault>("SELECT kind,language,publication_id,revision FROM template_defaults WHERE company_id=@company AND kind=@kind AND language=@language",new{company,kind,language});
 public async Task SaveTemplateDefaultAsync(Actor a,TemplateDefault rule){var args=new{a.CompanyId,rule.Kind,rule.Language,rule.PublicationId,rule.Revision,actor=a.Id};if(rule.Revision==0)await Execute("INSERT INTO template_defaults(company_id,kind,language,publication_id,updated_by) VALUES(@CompanyId,@Kind,@Language,@PublicationId,@actor)",args);else Changed(await Execute("UPDATE template_defaults SET publication_id=@PublicationId,revision=revision+1,updated_by=@actor,updated_at=now() WHERE company_id=@CompanyId AND kind=@Kind AND language=@Language AND revision=@Revision",args));await Audit(a,"template.default",rule.PublicationId,"更新指定单据类型与语言的默认发布版本");}
}
