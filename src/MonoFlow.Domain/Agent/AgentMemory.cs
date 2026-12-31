namespace MonoFlow.Domain;

public sealed class AgentMemory
{
 public Guid Id {get;set;}
 public Guid? UserId {get;set;}
 public string Category {get;set;}="";
 public string Content {get;set;}="";
 public string Source {get;set;}="";
 public Guid? SourceTurnId {get;set;}
 public Guid? ConversationId {get;set;}
 public DateTime UpdatedAt {get;set;}
 public long Revision {get;set;}
 public string? PreviousContent {get;set;}
 public string Pending {get;set;}="";
 public Guid? TargetId {get;set;}
 public long? TargetRevision {get;set;}
}

public sealed record MemorySettings(bool Enabled,bool Learn,bool Recall);
