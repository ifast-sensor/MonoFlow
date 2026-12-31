using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class DocumentNumberRule
{
 public string Kind{get;set;}="QT";public int Year{get;set;}=BusinessDate.Today.Year;public string Prefix{get;set;}="QT";
 public int Width{get;set;}=6;public long Revision{get;set;}public bool Open{get;set;}=true;public long LastValue{get;set;}
 public string Preview=>LastValue==long.MaxValue?"序号已达上限":DocumentNumbers.Format(Prefix,Year,LastValue+1,Width);
}
public sealed record NumberYearAction(string Kind,int Year,long Revision,Guid Key,bool Open);
public partial interface IWorkspace
{
 Task<IReadOnlyList<DocumentNumberRule>> NumberRulesAsync(Guid company);
 Task SaveNumberRuleAsync(Actor actor,DocumentNumberRule rule);
 Task SetNumberYearAsync(Actor actor,NumberYearAction command);
}
public sealed class DocumentNumberService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<IReadOnlyList<DocumentNumberRule>> GetAsync()=>run.Query((db,a)=>{a.Require("system.number");return db.NumberRulesAsync(a.CompanyId);});
 public Task<Guid> SaveAsync(DocumentNumberRule input,Guid key)=>run.Write(async(db,a)=>
 {
  a.Require("system.number");if(!DocumentNumbers.Kinds.Contains(input.Kind)||input.Year is <2000 or >9999||input.Width is <1 or >12)throw new RuleViolation("编号规则无效。");
  var rule=new DocumentNumberRule{Kind=input.Kind,Year=input.Year,Prefix=Rules.Code(input.Prefix),Width=input.Width,Revision=input.Revision};
  _=DocumentNumbers.Format(rule.Prefix,rule.Year,1,rule.Width);
  return await BusinessExecutor.Once(db,a,"system.number.rule",key,rule,async()=>{var old=(await db.NumberRulesAsync(a.CompanyId)).SingleOrDefault(x=>x.Kind==rule.Kind&&x.Year==rule.Year);BusinessExecutor.Version(old?.Revision??0,rule.Revision);if(old?.LastValue>0)throw new RuleViolation("该年度已发号，编号格式已锁定。请安排未发号年度规则。");await db.SaveNumberRuleAsync(a,rule);return a.CompanyId;});
 });
 public Task<Guid> SetYearAsync(NumberYearAction cmd)=>run.Write(async(db,a)=>
 {
  a.Require("system.number");return await BusinessExecutor.Once(db,a,"system.number.year",cmd.Key,cmd,async()=>{var old=(await db.NumberRulesAsync(a.CompanyId)).SingleOrDefault(x=>x.Kind==cmd.Kind&&x.Year==cmd.Year)??throw new RuleViolation("编号年度不存在。");BusinessExecutor.Version(old.Revision,cmd.Revision);await db.SetNumberYearAsync(a,cmd);return a.CompanyId;});
 });
}
