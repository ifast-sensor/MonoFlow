using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<DocumentNumberRule>> NumberRulesAsync(Guid company)=>Query<DocumentNumberRule>("SELECT r.*,coalesce(c.last_value,0) last_value FROM number_rules r LEFT JOIN number_counters c USING(company_id,kind,year) WHERE r.company_id=@company ORDER BY r.year DESC,r.kind",new{company});
 public async Task SaveNumberRuleAsync(Actor a,DocumentNumberRule r)
 {
  if(r.Revision==0)await Execute("INSERT INTO number_rules(company_id,kind,year,prefix,width) VALUES(@CompanyId,@Kind,@Year,@Prefix,@Width)",new{a.CompanyId,r.Kind,r.Year,r.Prefix,r.Width});
  else Changed(await Execute("UPDATE number_rules SET prefix=@Prefix,width=@Width,revision=revision+1 WHERE company_id=@CompanyId AND kind=@Kind AND year=@Year AND revision=@Revision AND NOT EXISTS(SELECT 1 FROM number_counters c WHERE c.company_id=@CompanyId AND c.kind=@Kind AND c.year=@Year)",new{a.CompanyId,r.Kind,r.Year,r.Prefix,r.Width,r.Revision}));
  await Audit(a,"system.number.rule",a.CompanyId,$"{r.Kind} {r.Year} 编号规则配置");
 }
 public async Task SetNumberYearAsync(Actor a,NumberYearAction c){Changed(await Execute("UPDATE number_rules SET open=@Open,revision=revision+1 WHERE company_id=@CompanyId AND kind=@Kind AND year=@Year AND revision=@Revision",new{a.CompanyId,c.Kind,c.Year,c.Revision,c.Open}));await Audit(a,"system.number.year",a.CompanyId,$"{c.Kind} {c.Year} {(c.Open?"开放":"封存")}");}
    private sealed class NumberRule {public string Prefix{get;set;}="";public int Width{get;set;}public long Revision{get;set;}public bool Open{get;set;}}
    private async Task<string> Number(Actor a,Guid id,string kind,DateOnly date)
    {
        // Only the current business year is provisioned automatically; explicit/closed rules win.
        if(date.Year==BusinessDate.Today.Year)await Execute("""
            INSERT INTO number_rules(company_id,kind,year,prefix,width)
            SELECT @CompanyId,@kind,@year,coalesce(previous.prefix,@kind),coalesce(previous.width,6)
            FROM (VALUES(1)) seed(n) LEFT JOIN (
                SELECT prefix,width FROM number_rules WHERE company_id=@CompanyId AND kind=@kind AND year<@year
                ORDER BY year DESC LIMIT 1
            ) previous ON true
            ON CONFLICT(company_id,kind,year) DO NOTHING
            """,new{a.CompanyId,kind,year=date.Year});
        var rule=(await One<NumberRule>("SELECT prefix,width,revision,open FROM number_rules WHERE company_id=@CompanyId AND kind=@kind AND year=@year",new{a.CompanyId,kind,year=date.Year}))??throw new RuleViolation($"{date.Year} 年度 {DocumentNumbers.Label(kind)}（{kind}） 编号规则尚未配置，请由管理员配置并开放；保留原业务日期，不改用当前日期绕过。","number_period_unconfigured");
        if(!rule.Open)throw new RuleViolation($"{date.Year} 年度 {DocumentNumbers.Label(kind)}（{kind}） 编号期间已关闭，请由管理员核对；保留原业务日期，不改用当前日期绕过。","number_period_closed");
        var sequence=await One<long>("INSERT INTO number_counters(company_id,kind,year,last_value) VALUES(@CompanyId,@kind,@year,1) ON CONFLICT(company_id,kind,year) DO UPDATE SET last_value=number_counters.last_value+1 WHERE number_counters.last_value<9223372036854775807 RETURNING last_value",new{a.CompanyId,kind,year=date.Year});
        if(sequence<=0)throw new RuleViolation("编号序列已达到上限，请联系管理员。");
        var number=DocumentNumbers.Format(rule.Prefix,date.Year,sequence,rule.Width);
        await Execute("INSERT INTO document_number_allocations VALUES(@CompanyId,@id,@kind,@number,@date,@sequence,@Revision)",new{a.CompanyId,id,kind,number,date,sequence,rule.Revision});
        await Audit(a,"document.number",id,$"分配 {number}；编号规则版本 {rule.Revision}");return number;
    }
}
