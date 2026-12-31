using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task<InterfaceLanguagePreference> InterfaceLanguageAsync(Actor a)
 {
  var preference=await One<InterfaceLanguagePreference>("SELECT company_id,user_id,language_override,revision FROM user_interface_preferences WHERE company_id=@CompanyId AND user_id=@Id",a)??new(){CompanyId=a.CompanyId,UserId=a.Id};
  preference.DefaultLanguage=(await SystemDisplaySettingsService.ReadAsync(this,a.CompanyId)).Language.Language;
  return preference;
 }
 public async Task SaveInterfaceLanguageAsync(Actor a,string? language,long revision)
 {
  if(revision==0)await Execute("INSERT INTO user_interface_preferences(company_id,user_id,language_override) VALUES(@CompanyId,@Id,@language)",new{a.CompanyId,a.Id,language});
  else Changed(await Execute("UPDATE user_interface_preferences SET language_override=@language,revision=revision+1,updated_at=now() WHERE company_id=@CompanyId AND user_id=@Id AND revision=@revision",new{a.CompanyId,a.Id,language,revision}));
  await Audit(a,"user.language",a.Id,"修改本人界面语言");
 }
}
