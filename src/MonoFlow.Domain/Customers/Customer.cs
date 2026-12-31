namespace MonoFlow.Domain;

public sealed class Customer
{
    public string MatchKind { get; set; } = "";
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CompanyId { get; set; }
    public Guid OwnerId { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public string ShortName { get; set; } = "";
    public string CustomerType { get; set; } = "企业";
    public string TaxNo { get; set; } = "";
    public string PaymentTerms { get; set; } = "";
    public string AccountName{get;set;}="";public string BankName{get;set;}="";public string BankAccount{get;set;}="";public string BankCode{get;set;}="";
    public bool Active { get; set; } = true;
    public long Version { get; set; }
    public List<Contact> Contacts { get; set; } = [];
    public List<Address> Addresses { get; set; } = [];
    public IReadOnlySet<Guid> BusinessUsers { get; set; } = new HashSet<Guid>();
    public ResourceAccess Access => new(CompanyId, OwnerId, BusinessUsers);
    public void Validate(ICollection<string>? problems = null)
    {
        // Always collect, then report once: every caller (form or assistant) gets the complete list instead of
        // one defect per attempt. A caller that is already gathering problems keeps them in its own list.
        var sink = problems ?? new List<string>();
        Code = Rules.Code(Code, sink); Name = Rules.Required(Name, "客户名称", 120, sink);
        Rules.Length(ShortName, 60, sink, "客户简称"); Rules.Length(CustomerType, 30, sink, "客户类型"); Rules.Length(TaxNo, 40, sink, "税号"); Rules.Length(PaymentTerms, 1000, sink, "付款条件");Rules.Length(AccountName,160,sink,"账户名称");Rules.Length(BankName,160,sink,"开户银行");Rules.Length(BankAccount,160,sink,"银行账号");Rules.Length(BankCode,40,sink,"联行号");
        if (Contacts.Any(x => x.Id == Guid.Empty) || Addresses.Any(x => x.Id == Guid.Empty) || Contacts.Select(x => x.Id).Distinct().Count() != Contacts.Count || Addresses.Select(x => x.Id).Distinct().Count() != Addresses.Count) throw new RuleViolation("联系人或地址标识无效或重复。");
        if (Contacts.Count > 50 || Addresses.Count > 50) throw new RuleViolation("联系人或地址数量超过上限。");
        if (Contacts.Count(x => x.Primary && x.Active) > 1 || Addresses.Count(x => x.DefaultShipping && x.Active) > 1 || Addresses.Count(x => x.DefaultBilling && x.Active) > 1)
            throw new RuleViolation("主联系人、默认收货地址和默认开票地址各只能有一个。");
        // Contacts and addresses are reported with their position: the assistant used to learn one bad row per attempt.
        for (var i = 0; i < Contacts.Count; i++) { var x = Contacts[i]; var at = $"第 {i + 1} 个联系人"; x.Name = Rules.Required(x.Name, at + "姓名", 80, sink); Rules.Length(x.Phone, 50, sink, at + "电话"); Rules.Length(x.Email, 160, sink, at + "邮箱"); Rules.Length(x.JobTitle,100,sink,at + "职务"); }
        for (var i = 0; i < Addresses.Count; i++) { var x = Addresses[i]; var at = $"第 {i + 1} 个地址"; x.Label = Rules.Required(x.Label, at + "名称", 80, sink); x.Line = Rules.Required(x.Line, at + "详细地址", 500, sink); Rules.Length(x.Recipient, 80, sink, at + "收货人"); Rules.Length(x.Phone, 50, sink, at + "电话"); Rules.Length(x.Country,80,sink,at + "国家");Rules.Length(x.Province,80,sink,at + "省份");Rules.Length(x.City,80,sink,at + "城市");Rules.Length(x.District,80,sink,at + "区县");Rules.Length(x.PostalCode,20,sink,at + "邮编"); }
        if (problems is null && Rules.Violation(sink) is {} invalid) throw invalid;
    }
}
public sealed class Contact
{
    public string JobTitle {get;set;}="";
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public bool Primary { get; set; }
    public bool Active { get; set; } = true;
}
public sealed class Address
{
    public string Country{get;set;}="";public string Province{get;set;}="";public string City{get;set;}="";public string District{get;set;}="";public string PostalCode{get;set;}="";
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Label { get; set; } = "";
    public string Line { get; set; } = "";
    public string Recipient { get; set; } = "";
    public string Phone { get; set; } = "";
    public bool DefaultShipping { get; set; }
    public bool DefaultBilling { get; set; }
    public bool Active { get; set; } = true;
}
