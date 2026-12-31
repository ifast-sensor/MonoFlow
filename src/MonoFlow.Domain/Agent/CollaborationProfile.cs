using System.Text.Json;
using System.Text.Json.Serialization;
namespace MonoFlow.Domain;

public sealed class CollaborationProfile
{
 public Guid CompanyId{get;set;} public Guid UserId{get;set;}
 public bool MemoryEnabled{get;set;}=true;
 public bool LearnMemory{get;set;}=true;
 public bool RecallHistory{get;set;}=true;
 public bool Enabled{get;set;}=true;
 public string Summary{get;set;}=""; public string ProfileJson{get;set;}="{}";
 public long Revision{get;set;} public long Generation{get;set;}=1;
 public long ObservedTurnCount{get;set;}
 public string GeneratedByModel{get;set;}=""; public DateTime? GeneratedAt{get;set;}
 public CollaborationProfileProjection? Projection=>Summary.Length==0?null:CollaborationProfileProjection.Parse(ProfileJson);
}

public sealed record CollaborationProfileProjection(string CommunicationStyle,string WorkflowPreference,string EvidenceExpectation,string DeliverablePreference,string TechnicalContext)
{
 static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
 public static CollaborationProfileProjection Parse(string json)
 {
  try{return ParseCore(json);}catch(JsonException){throw new RuleViolation("协作偏好摘要格式无效。");}
 }
 static CollaborationProfileProjection ParseCore(string json)
 {
  using var document=JsonDocument.Parse(json,new(){MaxDepth=4});
  string[] fields=["communicationStyle","workflowPreference","evidenceExpectation","deliverablePreference","technicalContext"];
  var root=document.RootElement;
  if(root.ValueKind!=JsonValueKind.Object||root.EnumerateObject().Count()!=fields.Length||fields.Any(f=>!root.TryGetProperty(f,out var v)||v.ValueKind!=JsonValueKind.String))throw new RuleViolation("协作偏好摘要格式无效。");
  var p=JsonSerializer.Deserialize<CollaborationProfileProjection>(json,Json)!;
  static string Clean(string value){value=value.ReplaceLineEndings(" ").Trim();if(value.Length is <1 or >120||value.Any(char.IsControl))throw new RuleViolation("协作偏好摘要格式无效。");return value;}
  return new(Clean(p.CommunicationStyle),Clean(p.WorkflowPreference),Clean(p.EvidenceExpectation),Clean(p.DeliverablePreference),Clean(p.TechnicalContext));
 }
 public string ToJson()=>JsonSerializer.Serialize(this,Json);
 [JsonIgnore]public string Summary=>$"表达方式：{CommunicationStyle}\n协作节奏：{WorkflowPreference}\n证据与验证：{EvidenceExpectation}\n交付偏好：{DeliverablePreference}\n技术上下文：{TechnicalContext}";
}

public sealed class CollaborationProfileJob
{
 public Guid CompanyId{get;set;} public Guid UserId{get;set;} public Guid TurnId{get;set;}
 public long Generation{get;set;} public long ObservedNumber{get;set;} public int Attempts{get;set;}
}
