using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task<Guid?> InstallationCompanyAsync(){var companies=await Query<Guid>("SELECT id FROM companies ORDER BY id LIMIT 2");return companies.Count==1?companies[0]:null;}
 public Task<IReadOnlyList<StoredSetting>> DisplaySettingsAsync(Guid company)=>Query<StoredSetting>("SELECT key,payload::text,revision FROM system_settings WHERE company_id=@company AND key IN ('display.branding','display.business_numbers','display.language')",new{company});
 public Task<StoredSetting?> DocumentResourceSettingAsync(Guid company)=>One<StoredSetting>("SELECT key,payload::text,revision FROM system_settings WHERE company_id=@company AND key='processing.resources'",new{company});
 public async Task SaveSettingAsync(Actor a,string key,string payload,long revision)
 {
  if(revision==0)await Execute("INSERT INTO system_settings(company_id,key,payload,updated_by) VALUES(@CompanyId,@key,@payload::jsonb,@Id)",new{a.CompanyId,a.Id,key,payload});
  else Changed(await Execute("UPDATE system_settings SET payload=@payload::jsonb,revision=revision+1,updated_by=@Id,updated_at=now() WHERE company_id=@CompanyId AND key=@key AND revision=@revision",new{a.CompanyId,a.Id,key,payload,revision}));
  await Audit(a,key,a.CompanyId,"更新配置");
 }
}
