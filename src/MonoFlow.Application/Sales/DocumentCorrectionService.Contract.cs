using System.ComponentModel;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record ContractCorrectionChoice(Guid? Id,string Name,string Detail="",long Version=0)
{
 public string Display=>string.IsNullOrEmpty(Detail)?Name:$"{Name} · {Detail}";
 internal static ContractCorrectionChoice From(SigningParty party)=>new(party.Id,party.Profile.Name,party.Profile.TaxNumber,party.Version);
}
public sealed record ContractCorrectionChange(ContractCorrectionChoice Before,ContractCorrectionChoice After);
public sealed record ContractNumberChange(string Before,string After);
public sealed record ContractContactChange(ContactSnapshot Before,ContactSnapshot After);
public sealed record ContractContactEdit(
 [property: Description("对方联系人姓名。有电话或邮箱时须有姓名。")] string? Name=null,
 [property: Description("对方联系人电话。")] string? Phone=null,
 [property: Description("对方联系人邮箱。")] string? Email=null)
{
 public static ContractContactEdit? Difference(ContactSnapshot before,ContactSnapshot after)=>
  before==after?null:new(before.Name!=after.Name?after.Name:null,before.Phone!=after.Phone?after.Phone:null,before.Email!=after.Email?after.Email:null);

 internal ContactSnapshot Apply(ContactSnapshot before)
 {
  if(Name is null&&Phone is null&&Email is null)throw new RuleViolation("请填写需要纠正的联系人字段。");
  var name=Name??before.Name;
  // 手填另一个姓名时清除旧名片关联，仅改联络方式时保留原关联。
  var after=new ContactSnapshot(name==before.Name&&name.Length>0?before.Id:null,name,Phone??before.Phone,Email??before.Email);
  after.Validate();
  return after;
 }
}
public sealed record ContractCorrectionOptions(string Owner,string SigningParty,string ExternalNumber,bool DirectArchive,IReadOnlyList<PersonOption> People,IReadOnlyList<ContractCorrectionChoice> Parties)
{
 public ContactSnapshot Contact{get;init;}=ContactSnapshot.Empty;
}

public partial interface IWorkspace
{
 Task<IReadOnlyList<PersonOption>> ActiveStaffAsync(Guid company,Guid? id=null);
}

public sealed partial class DocumentCorrectionService
{
 static async Task<ContractCorrectionOptions> ContractOptionsAsync(IWorkspace db,Actor a,Contract contract)
 {
  var parties=await db.SigningPartiesAsync(a.CompanyId,false);
  return new ContractCorrectionOptions(contract.OwnerName,contract.SigningPartyName,contract.ExternalNumber,contract.DirectArchive,(await db.ActiveStaffAsync(a.CompanyId)).Where(p=>p.Id!=contract.OwnerId).ToArray(),
   parties.Where(p=>p.Id!=contract.SigningPartyId).Select(ContractCorrectionChoice.From).ToArray()){Contact=contract.BusinessContact};
 }

 static async Task<DocumentCorrectionDocument> CorrectContractFieldsAsync(IWorkspace db,Actor a,DocumentCorrectionInput input,DocumentCorrectionDocument document)
 {
  // Only names and identifiers enter the shared preview. The stored party profile also contains bank details.
  var contract=await db.ContractAsync(a.CompanyId,document.Id,amounts:input.SigningPartyId.HasValue)??throw new RuleViolation("合同不存在。");
  if(input.OwnerId is {} ownerId&&ownerId!=contract.OwnerId){
   var person=await DocumentOwners.ResolveAsync(db,a,ownerId);
   document=document with{Owner=new(new(contract.OwnerId,contract.OwnerName),new(person.Id,person.Name,person.Login))};
  }
  if(input.SigningPartyId is {} partyId&&partyId!=contract.SigningPartyId){
   var party=await db.SigningPartyAsync(a.CompanyId,partyId);
   if(party is not {Active:true})throw new RuleViolation("签约主体不存在或已停用，请重新选择。");
   party.Profile.Validate();
   document=document with{SigningParty=new(new(contract.SigningPartyId,contract.SigningPartyName,contract.SigningParty?.TaxNumber??""),ContractCorrectionChoice.From(party))};
  }
  if(input.Contact is {} edit){
   var before=contract.BusinessContact;
   var after=edit.Apply(before);
   if(after!=before)document=document with{Contact=new(before,after)};
  }
  if(input.ExternalNumber is {} number&&number!=contract.ExternalNumber)
   document=document with{ExternalNumber=new(contract.ExternalNumber,number)};
  return document;
 }
}
