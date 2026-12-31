namespace MonoFlow.Domain;

// A customer's identity comes from the authenticated account, never a model argument.
public static class KnowledgeAccess
{
 public static readonly IReadOnlyList<string> Visibilities=Array.AsReadOnly(new[]{"private","shared","customer"});
 public static bool ValidVisibility(string value)=>Visibilities.Contains(value);
 public static bool CanReadDocument(Actor a,KnowledgeDocument d)=>d.RemovedAt is null&&CanReadHistory(a,d);
 // History can outlive the source; current ownership, visibility and customer publication still apply.
 public static bool CanReadHistory(Actor a,KnowledgeDocument d)=>a.Has("knowledge.view")&&a.CompanyId==d.CompanyId&&(a.IsCustomer?d.Visibility=="customer"&&d.PublishedVersionId.HasValue:d.OwnerId==a.Id||d.Visibility is "shared" or "customer");
 public static bool CanReadVersion(Actor a,KnowledgeDocument d,Guid version)=>CanReadDocument(a,d)&&(!a.IsCustomer||d.PublishedVersionId==version);
 public static void RequireMaintain(Actor a,KnowledgeDocument d)
 {a.Require("knowledge.write");if(!CanReadDocument(a,d)||a.IsCustomer||d.OwnerId!=a.Id)throw new RuleViolation("只有资料所有者可以维护资料。");}
 public static Guid? SearchVersionId(Actor a,KnowledgeDocument d)=>CanReadDocument(a,d)?a.IsCustomer?d.PublishedVersionId:d.ActiveVersionId:null;
}
public sealed record KnowledgeAccessChange(Guid Id,long Version,Guid Key,string Action,string Visibility="",Guid? VersionId=null);
