using MonoFlow.Domain;
namespace MonoFlow.Application;
public partial interface IWorkspace
{
 Task<IReadOnlyList<SigningParty>> SigningPartiesAsync(Guid company,bool includeInactive);
 Task<SigningParty?> SigningPartyAsync(Guid company,Guid id);
 Task SaveSigningPartyAsync(Actor actor,SigningParty party);
 Task SaveContractPartyAsync(Guid company,Guid versionId,Guid? partyId,SigningPartyProfile? profile);
 Task SelectContractOutputAsync(Actor actor,Contract contract,Guid output);
}
public sealed class SigningPartyService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 internal static bool CanRead(Actor a)=>a.Has("business.setting")||a.Has("contract.write")&&a.Has("contract.amount.read");
 internal static void RequireRead(Actor a,bool manage=false){if(manage)a.Require("business.setting");else if(!a.Has("business.setting")){a.Require("contract.write");a.Require("contract.amount.read");}}
 public Task<IReadOnlyList<SigningParty>> ListAsync(bool manage=false)=>run.Query((db,a)=>{RequireRead(a,manage);return db.SigningPartiesAsync(a.CompanyId,manage);});
 internal static void Validate(Actor a,SigningParty party)
 {
  a.Require("business.setting");if(party.Id==Guid.Empty)throw new RuleViolation("签约主体标识无效。");party.Label=Rules.Required(party.Label,"主体简称",80);var profile=party.Profile;profile.Validate();party.Profile=profile;if(party.Default&&!party.Active)throw new RuleViolation("默认签约主体必须启用。");
 }
 public Task<Guid> SaveAsync(SigningParty party,Guid key)=>run.Write((db,a)=>SaveWithinAsync(db,a,party,key));
 internal static Task<Guid> SaveWithinAsync(IWorkspace db,Actor a,SigningParty party,Guid key)
 {
  Validate(a,party);
  return BusinessExecutor.Once(db,a,"signing.party.save",key,party,async()=>{await db.SaveSigningPartyAsync(a,party);return party.Id;});
 }
 internal static async Task<SigningParty?> ResolveDefaultAsync(IWorkspace db,Guid company)
 {
  var parties=await db.SigningPartiesAsync(company,false);return parties.SingleOrDefault(p=>p.Default)??(parties.Count==1?parties[0]:null);
 }
 internal static async Task<string> ResolveIssuerNameAsync(IWorkspace db,Guid company)
 {
  var party=await ResolveDefaultAsync(db,company);return party?.Profile.Name??"";
 }
 internal static async Task<(Guid? Id,SigningPartyProfile? Profile)> ResolveAsync(IWorkspace db,Actor a,ContractDraft draft,Contract? old)
 {
  if(old is not null&&!draft.RefreshSigningParty&&(draft.SigningPartyId is null||draft.SigningPartyId==old.SigningPartyId))return(old.SigningPartyId,old.SigningParty);
  var id=draft.SigningPartyId;
  if(id is null&&old is null&&!draft.RefreshSigningParty){id=(await ResolveDefaultAsync(db,a.CompanyId))?.Id;}
  if(id is null)return(null,null);
  var party=await db.SigningPartyAsync(a.CompanyId,id.Value);if(party is null||!party.Active)throw new RuleViolation("签约主体不存在或已停用，请重新选择。");party.Profile.Validate();return(party.Id,party.Profile);
 }
}
