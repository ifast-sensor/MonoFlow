using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class InterfaceLanguagePreference
{
 public Guid CompanyId {get;set;} public Guid UserId {get;set;}
 public string? LanguageOverride {get;set;} public long Revision {get;set;}
 public string DefaultLanguage {get;set;}="zh-CN";
 public string EffectiveLanguage => LanguageOverride ?? DefaultLanguage;
}
public partial interface IWorkspace
{
 Task<InterfaceLanguagePreference> InterfaceLanguageAsync(Actor actor);
 Task SaveInterfaceLanguageAsync(Actor actor, string? language, long revision);
}
public sealed class InterfaceLanguageService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<InterfaceLanguagePreference> GetAsync()=>run.Query((db,a)=>{Require(a);return db.InterfaceLanguageAsync(a);});
 public Task<InterfaceLanguagePreference> SaveAsync(string? language,long revision)=>run.Write(async(db,a)=>
 {
  Require(a);if(language is not null and not "zh-CN" and not "en-US")throw new RuleViolation("不支持的界面语言。");
  var old=await db.InterfaceLanguageAsync(a);if(old.Revision!=revision)throw new RuleViolation("语言设置已在其他窗口更新，请刷新后重试。");
  await db.SaveInterfaceLanguageAsync(a,language,revision);return await db.InterfaceLanguageAsync(a);
 });
 static void Require(Actor a){if(!a.Active)throw new RuleViolation("账号已停用，请重新登录。");}
}
