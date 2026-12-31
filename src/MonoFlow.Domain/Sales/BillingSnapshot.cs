namespace MonoFlow.Domain;
public sealed record BillingSnapshot
{
 public string Name{get;set;}="";public string TaxNo{get;set;}="";public string Address{get;set;}="";public string Phone{get;set;}="";public string AccountName{get;set;}="";public string BankCode{get;set;}="";public string Bank{get;set;}="";public string Account{get;set;}="";
 public void Validate(ICollection<string>? problems=null){var sink=problems??new List<string>();Name=Rules.Required(Name,"开票抬头",120,sink);Rules.Length(TaxNo,40,sink,"开票税号");Rules.Length(Address,500,sink,"开票地址");Rules.Length(Phone,50,sink,"开票电话");Rules.Length(Bank,160,sink,"开户银行");Rules.Length(Account,160,sink,"银行账号");Rules.Length(AccountName,160,sink,"账户名称");Rules.Length(BankCode,40,sink,"联行号");if(problems is null&&Rules.Violation(sink) is {} invalid)throw invalid;}
 public static BillingSnapshot Resolve(Customer customer,BillingSnapshot? requested,BillingSnapshot? previous)
 {
  var value=requested??previous??new(){Name=customer.Name,TaxNo=customer.TaxNo,AccountName=customer.AccountName,Bank=customer.BankName,Account=customer.BankAccount,BankCode=customer.BankCode,Address=customer.Addresses.FirstOrDefault(x=>x.Active&&x.DefaultBilling)?.Line??""};
  value=value with{};value.Validate();return value;
 }
}
