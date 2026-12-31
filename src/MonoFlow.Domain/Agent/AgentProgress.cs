namespace MonoFlow.Domain;

public enum AgentEventPart { Full, Overview, Thoughts, Progress, Sources }
public sealed record AgentEventDetails(IReadOnlyList<AgentProgressEvent> Events,IReadOnlySet<string> UnavailableSources);

// Public projections only: never include credentials, raw tool arguments or raw results.
public sealed record AgentProgressEvent(Guid TurnId,int Sequence,int Round,string Kind,string Tool,string Text,string Status)
{
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
 public bool HasDeferredSources{get;init;}
 public int? CallIndex{get;init;}public long? DurationMs{get;init;}
 public int? Page{get;init;}public int? Total{get;init;}
 public AgentProgressSummary? Summary{get;init;}
 public AgentProgressSummary? TitleDetail{get;init;}
 public IReadOnlyList<string> Suggestions{get;init;}=[];
 public DateTime CreatedAt{get;init;}=DateTime.UtcNow;
 public IReadOnlyList<AgentProductReference> Customers{get;init;}=[];
 public IReadOnlyList<AgentKnowledgeDocumentReference> KnowledgeDocuments{get;init;}=[];
 public IReadOnlyList<AgentTemplateReference> Templates{get;init;}=[];
 public IReadOnlyList<AgentOutputReference> Outputs{get;init;}=[];
 public IReadOnlyList<AgentArtifactReference> Artifacts{get;init;}=[];
 public IReadOnlyList<AgentFileReference> Files{get;init;}=[];
 public IReadOnlyList<AgentGeneratedFileReference> GeneratedFiles{get;init;}=[];
 public IReadOnlyList<KnowledgeReference> Knowledge{get;init;}=[];
 public IReadOnlyList<AgentDocumentReference> Documents{get;init;}=[];
 public IReadOnlyList<AgentProductReference> Products{get;init;}=[];
 public string NativeId{get;init;}="";
 public IReadOnlyList<AgentWebReference> Web{get;init;}=[];
}
public sealed record AgentWebReference(string Url,string Title,string Kind,DateTime ObservedAt)
{public string Description{get;init;}="";}
public sealed record AgentProgressSummary(string Key,params string[] Values);
public sealed record AgentProductReference(Guid Id,string Code,string Name,long Version,DateTime ObservedAt);

public sealed record AgentFileReference(Guid Id,string Filename,string Sha256,IReadOnlyList<string> Locations){public int? TotalPages{get;init;}public int? ReadPages{get;init;}public bool? IsComplete{get;init;}public IReadOnlyList<int> ReviewPages{get;init;}=[];}
public sealed record AgentGeneratedFileReference(Guid Id,string Name,string Format,long Size);

public sealed record AgentOutputReference(Guid Id,string Number,string Format,string State,long SourceVersion);

public sealed record AgentArtifactReference(Guid Id,string Title,string Layout,string Format,long Size);

public sealed record AgentKnowledgeDocumentReference(Guid Id,string Title,long Version);

public sealed record AgentTemplateReference(Guid Id,string Kind,string Name,long Version,int Revision,string State);
