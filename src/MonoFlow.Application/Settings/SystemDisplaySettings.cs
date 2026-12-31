using System.Text.Json;
using System.Globalization;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record BrandingPolicy(string Name="易单",string Subtitle="智能业务协同系统",string Initial="M",string Copyright="© {Year} 易单 · MonoFlow",long Revision=0)
{
 public BrandingPolicy Validated()=>this with{Name=Rules.Required(Name,"产品名称",40),Subtitle=Rules.Required(Subtitle,"产品副标题",60),Initial=Rules.Required(Initial,"品牌简称",4),Copyright=Rules.Required(Copyright,"版权文案",200)};
 public string Footer=>Copyright.Replace("{Year}",BusinessDate.Today.Year.ToString(CultureInfo.InvariantCulture));
}
public sealed record NumberDisplayPolicy(int ParameterDigits=3,int PriceDigits=2,long Revision=0)
{
 public void Validate(){if(ParameterDigits is <0 or >10||PriceDigits is <2 or >6)throw new RuleViolation("显示精度无效。");}
}
public sealed record DefaultLanguagePolicy(string Language="zh-CN",long Revision=0);
public sealed record SystemDisplaySettings(BrandingPolicy Branding,NumberDisplayPolicy Numbers,DefaultLanguagePolicy Language);
public sealed class StoredSetting{public string Key{get;set;}="";public string Payload{get;set;}="";public long Revision{get;set;}}
public partial interface IWorkspace
{
 Task<Guid?> InstallationCompanyAsync();
 Task<IReadOnlyList<StoredSetting>> DisplaySettingsAsync(Guid company);
 Task SaveSettingAsync(Actor actor,string key,string payload,long revision);
}
public sealed class SystemDisplaySettingsService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<SystemDisplaySettings> GetAsync()=>run.Query((db,a)=>ReadAsync(db,a.CompanyId));
 // Anonymous login can see only the three public display settings of a single-company installation.
 public Task<SystemDisplaySettings> PublicAsync()=>database.QueryAsync(async db=>await db.InstallationCompanyAsync() is Guid company?await ReadAsync(db,company):new(new(),new(),new()));
 public static async Task<SystemDisplaySettings> ReadAsync(IWorkspace db,Guid company)
 {
  var rows=await db.DisplaySettingsAsync(company);
  T Read<T>(string key,T fallback){var row=rows.SingleOrDefault(x=>x.Key==key);return row is null?fallback:JsonSerializer.Deserialize<T>(row.Payload)!;}
  var brand=Read("display.branding",new BrandingPolicy());var nums=Read("display.business_numbers",new NumberDisplayPolicy());var lang=Read("display.language",new DefaultLanguagePolicy());
  return new(brand with{Revision=rows.SingleOrDefault(x=>x.Key=="display.branding")?.Revision??0},nums with{Revision=rows.SingleOrDefault(x=>x.Key=="display.business_numbers")?.Revision??0},lang with{Revision=rows.SingleOrDefault(x=>x.Key=="display.language")?.Revision??0});
 }
 public Task<Guid> SaveBrandingAsync(BrandingPolicy input,Guid key)=>Save("display.branding",input.Validated(),input.Revision,key);
 public Task<Guid> SaveNumbersAsync(NumberDisplayPolicy input,Guid key){input.Validate();return Save("display.business_numbers",input,input.Revision,key);}
 public Task<Guid> SaveLanguageAsync(DefaultLanguagePolicy input,Guid key){if(input.Language is not("zh-CN" or "en-US"))throw new RuleViolation("不支持的界面语言。");return Save("display.language",input,input.Revision,key);}
 Task<Guid> Save<T>(string name,T input,long revision,Guid key)=>run.Write((db,a)=>{a.Require("system.setting");return BusinessExecutor.Once(db,a,name,key,input!,async()=>{await db.SaveSettingAsync(a,name,JsonSerializer.Serialize(input),revision);return a.CompanyId;});});
}
public static class BusinessNumberFormatter
{
 static readonly CultureInfo Culture=CultureInfo.InvariantCulture;
 public static string Parameter(decimal value,NumberDisplayPolicy p)=>value.ToString(p.ParameterDigits==0?"0":"0."+new string('#',p.ParameterDigits),Culture);
 public static string Price(decimal value,NumberDisplayPolicy p)=>value.ToString("#,##0.00"+new string('#',p.PriceDigits-2),Culture);
 public static string Amount(decimal value)=>value.ToString("#,##0.00",Culture);
 public static string Quantity(decimal value)=>value.ToString("#,##0",Culture);
}
