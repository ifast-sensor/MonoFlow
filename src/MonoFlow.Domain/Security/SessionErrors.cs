namespace MonoFlow.Domain;

public static class SessionErrors
{
 public static bool Is(Exception error)=>error is RuleViolation r&&r.Code is "session_required" or "session_expired" or "session_revoked";
 public static RuleViolation Required()=>new("请先登录。","session_required");
 public static RuleViolation Expired()=>new("登录已到期，请重新登录。","session_expired");
 public static RuleViolation Revoked()=>new("登录状态已失效，请重新登录。","session_revoked");
 public static string Message(string code)=>code switch{"session_required"=>Required().Message,"session_expired"=>Expired().Message,"session_revoked"=>Revoked().Message,_=>throw new ArgumentException("Not a session failure.",nameof(code))};
}
