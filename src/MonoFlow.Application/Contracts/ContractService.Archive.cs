using System.Security.Cryptography;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed class ContractArchiveInput
{
 public Guid Id{get;set;}=Guid.NewGuid();public Guid CustomerId{get;set;}
 public decimal? OpeningReceived{get;set;}
 public Guid? OwnerId{get;set;}
 [System.Text.Json.Serialization.JsonRequired]
 public DateOnly Date{get;set;}=BusinessDate.Today;
 public string Title{get;set;}="";public string ExternalNumber{get;set;}="";
 public decimal? Amount{get;set;}public string Note{get;set;}="";
 public string BusinessKind{get;set;}="other";public DateOnly? EffectiveFrom{get;set;}public DateOnly? EffectiveTo{get;set;}
 public Guid? SigningPartyId{get;set;}public ContactSnapshot? Contact{get;set;}=ContactSnapshot.Empty;
 public string CounterpartySigner{get;set;}="";public string CounterpartySignerTitle{get;set;}="";
}
public partial interface IWorkspace
{
 Task SaveContractArchiveAsync(Actor actor,ContractArchiveInput input,Customer customer);
 Task<bool> HasContractArchiveFileAsync(Guid company,Guid customer,string sha256);
}
// 历史合同保存原件及已知要素，可按原件补录标的，不建立订单及发货关系，也不补造审批或签署记录。
public sealed partial class ContractService
{
 internal static readonly string[] ArchivePermissions=["contract.view","contract.write","contract.archive","contract.amount.read","contract.attachment.upload","contract.attachment.read"];
 internal static async Task<Customer> ValidateArchiveAsync(IWorkspace db,Actor a,ContractArchiveInput input)
 {
  ResourceAuthorization.For("contract",DocumentOwners.Access(a,input.OwnerId)).Require(a,ArchivePermissions);
  input.OwnerId=(await DocumentOwners.ResolveAsync(db,a,input.OwnerId)).Id;
  if(!ContractKinds.Contains(input.BusinessKind))throw new RuleViolation("合同类型无效。");
  if(input.EffectiveFrom is not null&&input.EffectiveTo<input.EffectiveFrom)throw new RuleViolation("合同结束日期不能早于开始日期。");
  Rules.Length(input.CounterpartySigner,80);Rules.Length(input.CounterpartySignerTitle,100);
  if(input.Id==Guid.Empty)throw new RuleViolation("合同标识无效。");
  BusinessExecutor.NumberingDate(input.Date);Rules.Required(input.Title,"合同标题",160);Rules.Length(input.ExternalNumber,100);Rules.Length(input.Note,1000);
  if(input.Amount is decimal amount&&(amount<=0||amount!=PricingCalculator.Round(amount)))throw new RuleViolation("合同金额须为正数且保留两位小数；未知时请留空。");
  if(input.OpeningReceived is decimal opening){
   ResourceAuthorization.For("contract",DocumentOwners.Access(a,input.OwnerId)).Require(a,ContractReceiptService.Permissions("opening",true));
   if(a.IsCustomer||input.Amount is null||opening<0||opening>input.Amount||PricingCalculator.Round(opening)!=opening)throw new RuleViolation("请先核对合同金额，历史已收金额不能小于 0 或超过合同总额，最多两位小数。");
  }
  var customer=await db.CustomerAsync(a.CompanyId,input.CustomerId)??throw new RuleViolation("客户不存在或不可访问。");
  ResourceAuthorization.For("customer",customer.Access).Require(a,"customer.view");
  if(!customer.Active)throw new RuleViolation("客户已停用。");
  await ArchiveDetailsAsync(db,a,input);return customer;
 }
 // 归档只采用明确选择的信息，不把今天的默认主体或客户主联系人当作历史签约事实。
 internal static async Task<(Guid? PartyId,SigningPartyProfile? Party,ContactSnapshot Contact)> ArchiveDetailsAsync(IWorkspace db,Actor a,ContractArchiveInput input)
 {
  var party=await SigningPartyService.ResolveAsync(db,a,new(){SigningPartyId=input.SigningPartyId,RefreshSigningParty=true},null);
  var contact=await DocumentContactService.Resolve(db,a,input.CustomerId,input.Contact,ContactSnapshot.Empty);
  return(party.Id,party.Profile,contact);
 }
 public async Task<Guid> ArchiveAsync(ContractArchiveInput input,Guid key,string name,Stream stream)
 {
  await run.Read((db,a)=>ValidateArchiveAsync(db,a,input));
  var file=await AttachmentService.ReadUploadAsync(name,stream,images);
  return await run.Write((db,a)=>ArchiveWithinAsync(db,a,input,file,key));
 }
 internal static async Task<Guid> ArchiveWithinAsync(IWorkspace db,Actor a,ContractArchiveInput input,DocumentAttachment file,Guid key,bool staged=false)
 {
  var customer=await ValidateArchiveAsync(db,a,input);
  file.ContentType=AttachmentService.ValidateContent(file.Name,file.Data);file.Size=file.Data.LongLength;file.Sha256=Convert.ToHexString(SHA256.HashData(file.Data));
  // Reuse the short business-write lock for deduplication and number allocation.
  await db.LockSalesAsync(a.CompanyId);
  return await BusinessExecutor.Once(db,a,"contract.archive_import",key,new{input,file.Name,file.Sha256},async()=>
  {
   if(await db.HasContractArchiveFileAsync(a.CompanyId,input.CustomerId,file.Sha256))throw new RuleViolation("该客户已有相同原件的合同记录，请在有权查看的合同中核对，勿重复录入。","duplicate_attachment");
   if(await db.ContractAsync(a.CompanyId,input.Id) is not null)throw new RuleViolation("合同标识已被使用。");
   var details=await ArchiveDetailsAsync(db,a,input);
   await db.SaveContractArchiveAsync(a,input,customer);var contract=(await db.ContractAsync(a.CompanyId,input.Id))!;
   if(input.OpeningReceived is decimal opening){
    var gross=input.Amount!.Value;
    await db.SaveReceiptAsync(a,SettlementTarget.From(contract),new(){ContractId=contract.Id,Operation="opening",Amount=opening,Note="历史合同归档核实"},new(contract.Number,contract.Title,customer.Name,1,gross,opening,null,gross-opening,null),false);
   }
   await db.SaveContractPartyAsync(a.CompanyId,contract.VersionId,details.PartyId,details.Party);
   await db.SaveBusinessContactAsync("contract_versions",a.CompanyId,contract.VersionId,details.Contact);
   file.Category="合同正文";file.ContainsPrices=true;
   await db.AddAttachmentAsync(a,new("contract",contract.Id,contract.VersionId),contract.Version,file,staged?file.FileId:null);
   return contract.Id;
  });
 }
}
