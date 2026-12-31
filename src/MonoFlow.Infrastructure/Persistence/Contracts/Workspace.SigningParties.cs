using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public Task<IReadOnlyList<SigningParty>> SigningPartiesAsync(Guid company,bool includeInactive)=>Query<SigningParty>("SELECT id,version,label,active,is_default AS default,profile::text AS profile_json FROM signing_parties WHERE company_id=@company AND (@includeInactive OR active) ORDER BY is_default DESC,label,id",new{company,includeInactive});
 public Task<SigningParty?> SigningPartyAsync(Guid company,Guid id)=>One<SigningParty>("SELECT id,version,label,active,is_default AS default,profile::text AS profile_json FROM signing_parties WHERE company_id=@company AND id=@id",new{company,id});
 public async Task SaveSigningPartyAsync(Actor a,SigningParty p)
 {
  // Serialize default selection and optimistic writes for this company's small directory.
  await Execute("SELECT id FROM companies WHERE id=@CompanyId FOR UPDATE",a);
  var old=await SigningPartyAsync(a.CompanyId,p.Id);if((old?.Version??0)!=p.Version)throw new RuleViolation("主体资料已被其他人修改，请重新加载。");
  if(p.Default)await Execute("UPDATE signing_parties SET is_default=false,version=version+1 WHERE company_id=@CompanyId AND is_default AND id<>@Id",new{a.CompanyId,p.Id});
  if(old is null)await Execute("INSERT INTO signing_parties(id,company_id,label,active,is_default,profile,updated_by) VALUES(@Id,@CompanyId,@Label,@Active,@Default,@ProfileJson::jsonb,@by)",new{p.Id,a.CompanyId,p.Label,p.Active,p.Default,p.ProfileJson,by=a.Id});
  else Changed(await Execute("UPDATE signing_parties SET label=@Label,active=@Active,is_default=@Default,profile=@ProfileJson::jsonb,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{p.Id,a.CompanyId,p.Version,p.Label,p.Active,p.Default,p.ProfileJson,by=a.Id}));
  await Audit(a,"signing.party.save",p.Id,"更新我方签约主体");
 }
 public Task SaveContractPartyAsync(Guid company,Guid versionId,Guid? partyId,SigningPartyProfile? profile)=>Execute("UPDATE contract_versions SET signing_party_id=@partyId,signing_party_snapshot=@json::jsonb WHERE company_id=@company AND id=@versionId",new{company,versionId,partyId,json=profile is null?null:System.Text.Json.JsonSerializer.Serialize(profile)});
 public async Task SelectContractOutputAsync(Actor a,Contract c,Guid output)
 {await BumpContract(a,c);await Execute("UPDATE contract_versions SET body_output_id=@output WHERE company_id=@CompanyId AND id=@VersionId",new{a.CompanyId,c.VersionId,output});await Audit(a,"contract.body.select",c.Id,"选用本版本生成的合同正文");}
}
