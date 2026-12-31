namespace MonoFlow.Domain;

public sealed record AgentSchedule
{
 public string Frequency{get;set;}="daily";
 public string TimeZone{get;set;}="Asia/Shanghai";
 public DateOnly StartDate{get;set;}=BusinessDate.Today;
 public TimeOnly Time{get;set;}=new(9,0);
 public int[] Weekdays{get;set;}=[1];
 public int MonthDay{get;set;}=1;
 public int IntervalMinutes{get;set;}=60;
}
public sealed record AgentScheduledTaskDraft
{
 public Guid Id{get;set;}=Guid.NewGuid();public long Version{get;set;}
 public string Name{get;set;}="";public string Prompt{get;set;}="";public string OriginalInput{get;set;}="";
 public AgentSchedule Schedule{get;set;}=new();public bool Enabled{get;set;}=true;
 public string ConfirmationMode{get;set;}="manual";public string NotificationPolicy{get;set;}="all";
 public Guid? SourceConversationId{get;set;}public string ContextSnapshot{get;set;}="";
}
public sealed class AgentScheduledTask
{
 public Guid Id{get;set;}public Guid CompanyId{get;set;}public Guid OwnerId{get;set;}public long Version{get;set;}
 public string Name{get;set;}="";public string Prompt{get;set;}="";public string OriginalInput{get;set;}="";
 public string ScheduleJson{get;set;}="{}";public bool Enabled{get;set;}public DateTime? NextRunAt{get;set;}
 public string ConfirmationMode{get;set;}="manual";public string NotificationPolicy{get;set;}="all";
 public Guid? SourceConversationId{get;set;}public string ContextSnapshot{get;set;}="";public long AuthorizedRevision{get;set;}
 public bool NotifyWeixinSuccess{get;set;}
 public DateTime? DeletedAt{get;set;}public string LastState{get;set;}="";
}
public sealed class AgentScheduledRun
{
 public Guid Id{get;set;}public Guid CompanyId{get;set;}public Guid OwnerId{get;set;}public Guid TaskId{get;set;}public long TaskVersion{get;set;}
 public string Trigger{get;set;}="scheduled";public string OccurrenceKey{get;set;}="";public DateTime ScheduledFor{get;set;}
 public Guid? ConversationId{get;set;}public Guid? TurnId{get;set;}public string State{get;set;}="queued";
 public string Name{get;set;}="";public string Prompt{get;set;}="";public string ContextSnapshot{get;set;}="";
 public string ConfirmationMode{get;set;}="manual";public string NotificationPolicy{get;set;}="all";public long AuthorizedRevision{get;set;}
 public string Summary{get;set;}="";public DateTime? StartedAt{get;set;}public DateTime? FinishedAt{get;set;}
 public DateTime? ReadAt{get;set;}public DateTime? DismissedAt{get;set;}public Guid? LeaseOwner{get;set;}public DateTime? LeaseUntil{get;set;}
}
