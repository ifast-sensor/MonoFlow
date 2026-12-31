using System.Text.Json.Serialization;
namespace MonoFlow.Domain;
public sealed record ContactSnapshot(Guid? Id,string Name,string Phone,string Email)
{
 public static ContactSnapshot Empty=>new(null,"","","");
 public static ContactSnapshot From(Contact c)=>new(c.Id,c.Name,c.Phone,c.Email);
 public void Validate(ICollection<string>? problems=null){var sink=problems??new List<string>();if(Name is null||Phone is null||Email is null)throw new RuleViolation("联系人信息不能为 null。");Rules.Length(Name,80,sink,"联系人姓名");Rules.Length(Phone,50,sink,"联系人电话");Rules.Length(Email,160,sink,"联系人邮箱");if((Id.HasValue||Phone.Length>0||Email.Length>0)&&string.IsNullOrWhiteSpace(Name))Rules.Fail(sink,"请填写联系人姓名。");if(problems is null&&Rules.Violation(sink) is {} invalid)throw invalid;}
}
public abstract class ContactDocument
{
 public BillingSnapshot? Billing{get;set;}
 [JsonIgnore] public string? BillingJson{get=>Billing is null?null:System.Text.Json.JsonSerializer.Serialize(Billing);set=>Billing=value is null?null:System.Text.Json.JsonSerializer.Deserialize<BillingSnapshot>(value);}
 public Guid? ContactId{get;set;} public string ContactName{get;set;}="";public string ContactPhone{get;set;}="";public string ContactEmail{get;set;}="";
 [JsonIgnore] public ContactSnapshot BusinessContact{get=>new(ContactId,ContactName,ContactPhone,ContactEmail);set{ContactId=value.Id;ContactName=value.Name;ContactPhone=value.Phone;ContactEmail=value.Email;}}
}
public static class DocumentContacts
{
 public static ContactSnapshot Resolve(Customer customer,ContactSnapshot? requested,ContactSnapshot? previous=null)
 {
  var value=requested??previous??(customer.Contacts.FirstOrDefault(c=>c.Active&&c.Primary) is Contact primary?ContactSnapshot.From(primary):ContactSnapshot.Empty);
  value.Validate();
  if(value.Id is Guid id && value!=previous && !customer.Contacts.Any(c=>c.Id==id&&c.Active))throw new RuleViolation("请选择当前客户有效的联系人，或改为临时联系人。");
  return value;
 }
}
