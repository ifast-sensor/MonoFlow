using MonoFlow.Domain;
namespace MonoFlow.Application;

// Calendar rules are evaluated in local wall time; fixed intervals advance in UTC.
// Invalid DST wall times are skipped; ambiguous wall times use the earlier occurrence once.
public static class AgentScheduleCalculator
{
 public static void Validate(AgentSchedule s)
 {
  if(s.Frequency is not ("once" or "daily" or "weekdays" or "weekly" or "monthly" or "interval"))throw new RuleViolation("请选择有效的重复方式。");
  if(s.StartDate.Year is <2000 or >2099)throw new RuleViolation("开始日期须在 2000 至 2099 年之间。");
  if(s.Weekdays is null||s.Weekdays.Length>7||s.Weekdays.Any(d=>d is <0 or >6)||s.Frequency=="weekly"&&s.Weekdays.Length==0)throw new RuleViolation("请选择有效的星期。");
  if(s.MonthDay is <1 or >31||s.IntervalMinutes is <1 or >525600)throw new RuleViolation("每月日期或执行间隔无效。");
  try{TimeZoneInfo.FindSystemTimeZoneById(s.TimeZone);}catch(Exception e)when(e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException){throw new RuleViolation("请选择有效的时区。");}
 }
 static DateTime? Utc(TimeZoneInfo zone,DateTime local)
 {
  local=DateTime.SpecifyKind(local,DateTimeKind.Unspecified);
  if(zone.IsInvalidTime(local))return null;
  return zone.IsAmbiguousTime(local)?new DateTimeOffset(local,zone.GetAmbiguousTimeOffsets(local).Max()).UtcDateTime:TimeZoneInfo.ConvertTimeToUtc(local,zone);
 }
 public static IReadOnlyList<DateTime> NextOccurrences(AgentSchedule s,DateTime after,int count=3)
 {
  Validate(s);if(count is <1 or >10)throw new ArgumentOutOfRangeException(nameof(count));after=after.ToUniversalTime();
  var zone=TimeZoneInfo.FindSystemTimeZoneById(s.TimeZone);var first=Utc(zone,s.StartDate.ToDateTime(s.Time));
  if(s.Frequency=="once")return first>after?[first.Value]:[];
  if(s.Frequency=="interval")
  {
   if(first is null)throw new RuleViolation("开始时间处于时区跳时空档，请选择其他时间。");
   var ticks=TimeSpan.FromMinutes(s.IntervalMinutes).Ticks;var steps=after<first?0:(after.Ticks-first.Value.Ticks)/ticks+1;
   return Enumerable.Range(0,count).Select(i=>first.Value.AddTicks(checked((steps+i)*ticks))).ToArray();
  }
  var localDate=DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(after,zone));var date=localDate>s.StartDate?localDate:s.StartDate;var result=new List<DateTime>();
  for(var i=0;i<366*8&&result.Count<count;i++,date=date.AddDays(1))
  {
   if(s.Frequency=="weekdays"&&date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday||s.Frequency=="weekly"&&!s.Weekdays.Contains((int)date.DayOfWeek)||s.Frequency=="monthly"&&date.Day!=s.MonthDay)continue;
   var next=Utc(zone,date.ToDateTime(s.Time));if(next>after)result.Add(next.Value);
  }
  return result;
 }
 // Views must never throw while rendering a schedule the user is still editing or one prepared before a zone changed.
 public static IReadOnlyList<DateTime> Upcoming(AgentSchedule s)
 {
  try{return NextOccurrences(s,DateTime.UtcNow);}catch(Exception e)when(e is RuleViolation or TimeZoneNotFoundException or ArgumentException or OverflowException){return [];}
 }
 public static string Describe(AgentSchedule s,bool english=false)=>english?s.Frequency switch{
  "once"=>$"Once · {s.StartDate:yyyy-MM-dd} {s.Time:HH:mm}","weekdays"=>$"Mon–Fri {s.Time:HH:mm}","weekly"=>$"Weekly {string.Join(", ",s.Weekdays.Order().Select(d=>new[]{"Sun","Mon","Tue","Wed","Thu","Fri","Sat"}[d]))} {s.Time:HH:mm}","monthly"=>$"Day {s.MonthDay} of each month, {s.Time:HH:mm}","interval"=>$"Every {s.IntervalMinutes} minutes",_=>$"Daily {s.Time:HH:mm}"}:s.Frequency switch{
  "once"=>$"仅一次 · {s.StartDate:yyyy-MM-dd} {s.Time:HH:mm}","weekdays"=>$"周一至周五 {s.Time:HH:mm}",
  "weekly"=>$"每周 {string.Join("、",s.Weekdays.Order().Select(d=>new[]{"日","一","二","三","四","五","六"}[d]))} {s.Time:HH:mm}",
  "monthly"=>$"每月 {s.MonthDay} 日 {s.Time:HH:mm}","interval"=>$"每 {s.IntervalMinutes} 分钟",_=>$"每天 {s.Time:HH:mm}"};
}
