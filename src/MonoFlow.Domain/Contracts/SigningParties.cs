using System.Text.Json;
namespace MonoFlow.Domain;

public sealed record SigningPartyProfile
{
 public string Name{get;set;}="";public string EnglishName{get;set;}="";public string TaxNumber{get;set;}="";public string Address{get;set;}="";
 public string Contact{get;set;}="";public string Phone{get;set;}="";public string Email{get;set;}="";
 public string LegalRepresentative{get;set;}="";public string Signer{get;set;}="";public string SignerTitle{get;set;}="";
 public string AccountName{get;set;}="";public string BankName{get;set;}="";public string BankAccount{get;set;}="";public string BankCode{get;set;}="";
 public void Validate(ICollection<string>? problems=null)
 {
  // Every field is reported at once, and each length rule names its field: the assistant maintains a party
  // profile through prepare_signing_party and used to learn one bad field per attempt.
  var sink=problems??new List<string>();
  Name=Rules.Required(Name,"公司全称",160,sink);
  foreach(var (value,label) in new[]{(EnglishName,"英文名称"),(TaxNumber,"统一社会信用代码"),(Contact,"我方联系人"),(Phone,"联系电话"),(Email,"联系邮箱"),(LegalRepresentative,"法定代表人"),(Signer,"我方签署人"),(SignerTitle,"签署人职务"),(AccountName,"账户名称"),(BankName,"开户银行"),(BankAccount,"银行账号")})Rules.Length(value,160,sink,label);
  Rules.Length(Address,500,sink,"公司地址");Rules.Length(BankCode,40,sink,"联行号");
  if(problems is null&&Rules.Violation(sink) is {} invalid)throw invalid;
 }
}
public sealed class SigningParty
{
 public Guid Id{get;set;}=Guid.NewGuid();public long Version{get;set;}public string Label{get;set;}="";public bool Active{get;set;}=true;public bool Default{get;set;}
 public string ProfileJson{get;set;}="{}";
 public SigningPartyProfile Profile{get=>JsonSerializer.Deserialize<SigningPartyProfile>(ProfileJson)!;set=>ProfileJson=JsonSerializer.Serialize(value);}
}
