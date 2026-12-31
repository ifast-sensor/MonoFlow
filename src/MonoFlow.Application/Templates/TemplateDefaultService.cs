using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class TemplateDefault
{
 public string Kind{get;set;}="quotation";public string Language{get;set;}="zh-CN";public Guid PublicationId{get;set;}public long Revision{get;set;}
}
public sealed record TemplateDefaultOptions(IReadOnlyList<PrintTemplateOption> Publications,TemplateDefault? Chinese,TemplateDefault? English);
public partial interface IWorkspace
{
 Task<TemplateDefault?> TemplateDefaultAsync(Guid company,string kind,string language);
 Task SaveTemplateDefaultAsync(Actor a,TemplateDefault rule);
}
public sealed class TemplateDefaultService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<TemplateDefaultOptions> OptionsAsync(string kind)=>run.Read(async(db,a)=>
 {
  a.Require("template.manage");_=TemplateFields.For(kind);
  return new TemplateDefaultOptions(await db.PublishedTemplatesAsync(a.CompanyId,kind),await db.TemplateDefaultAsync(a.CompanyId,kind,"zh-CN"),await db.TemplateDefaultAsync(a.CompanyId,kind,"en-US"));
 });
 public Task<TemplateDefault?> ResolveAsync(string kind,string language)=>run.Read(async(db,a)=>{a.Require("template.use");Validate(kind,language);var rule=await db.TemplateDefaultAsync(a.CompanyId,kind,language);return rule is not null&&await db.PublishedTemplateAsync(a.CompanyId,rule.PublicationId)is not null?rule:null;});
 public Task<Guid> SaveAsync(TemplateDefault rule,Guid key)=>run.Write((db,a)=>SaveWithinAsync(db,a,rule,key));
 internal static async Task<Guid> SaveWithinAsync(IWorkspace db,Actor a,TemplateDefault rule,Guid key){a.Require("template.manage");a.Require("template.publish");Validate(rule.Kind,rule.Language);return await BusinessExecutor.Once(db,a,"template.default",key,rule,async()=>{var old=await db.TemplateDefaultAsync(a.CompanyId,rule.Kind,rule.Language);BusinessExecutor.Version(old?.Revision??0,rule.Revision);var template=await db.PublishedTemplateAsync(a.CompanyId,rule.PublicationId);if(template is null||template.Kind!=rule.Kind)throw new RuleViolation("请选择同类型当前已发布模板。");await db.SaveTemplateDefaultAsync(a,rule);return rule.PublicationId;});}
 static void Validate(string kind,string language){_=TemplateFields.For(kind);if(language is not("zh-CN" or "en-US"))throw new RuleViolation("模板语言无效。");}
}
