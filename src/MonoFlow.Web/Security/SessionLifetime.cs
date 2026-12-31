using System.Globalization;
using System.Security.Claims;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public static class SessionLifetime
{
 public const string ExpiryClaim="session_expires_at",IdClaim="session_id",VersionClaim="session_version";
 public static readonly TimeSpan Duration=TimeSpan.FromHours(8),RenewalInterval=TimeSpan.FromMinutes(5);
 public static readonly TimeSpan RememberedDuration=TimeSpan.FromDays(30);
 public static Claim Claim(DateTimeOffset expires)=>new(ExpiryClaim,expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
 public static DateTimeOffset Read(ClaimsPrincipal principal)
 {
  if(!long.TryParse(principal.FindFirstValue(ExpiryClaim),NumberStyles.None,CultureInfo.InvariantCulture,out var seconds))return DateTimeOffset.MinValue;
  try{return DateTimeOffset.FromUnixTimeSeconds(seconds);}catch(ArgumentOutOfRangeException){return DateTimeOffset.MinValue;}
 }
 public static void RequireActive(DateTimeOffset expires)
 {if(expires<=DateTimeOffset.UtcNow)throw SessionErrors.Expired();}
 public static AgentRunIdentity Identity(ClaimsPrincipal principal)
 {
  if(principal.Identity?.IsAuthenticated!=true||!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier),out var user))throw SessionErrors.Required();
  if(!Guid.TryParse(principal.FindFirstValue(IdClaim),out var session)||session==Guid.Empty||!long.TryParse(principal.FindFirstValue(VersionClaim),out var version)||version<1||Read(principal)==DateTimeOffset.MinValue)throw SessionErrors.Revoked();
  return new(user,version){SessionId=session,ExpiresAt=Read(principal)};
 }
 public static async Task<AgentRunIdentity> ValidateAsync(AgentRunIdentity identity,IAuthenticationService sessions,IWorkspace? workspace=null)
 {
  if(identity.SessionId==Guid.Empty)throw SessionErrors.Revoked();
  var expires=workspace is null?await sessions.SessionExpiryAsync(identity.SessionId,identity.UserId,identity.SessionVersion):await workspace.LoginSessionExpiryAsync(identity.SessionId,identity.UserId,identity.SessionVersion);
  if(expires is null)throw SessionErrors.Revoked();RequireActive(expires.Value);
  return identity with{ExpiresAt=expires.Value};
 }
 public static ClaimsPrincipal Principal(AgentRunIdentity identity,string name)=>new(new ClaimsIdentity(new[]{Claim(identity.ExpiresAt),new Claim(IdClaim,identity.SessionId.ToString()),new Claim(ClaimTypes.NameIdentifier,identity.UserId.ToString()),new Claim(ClaimTypes.Name,name),new Claim(VersionClaim,identity.SessionVersion.ToString(CultureInfo.InvariantCulture))},Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme));
 public static string LoginUrl(string path)=>"/login?returnUrl="+Uri.EscapeDataString(LocalReturnUrl(path));
 public static string LocalReturnUrl(string? path)=>!string.IsNullOrWhiteSpace(path)&&path.StartsWith('/')&&!path.StartsWith("//")&&!path.Contains('\\')&&!path.Any(char.IsControl)&&!path.StartsWith("/auth/",StringComparison.OrdinalIgnoreCase)&&!path.StartsWith("/login",StringComparison.OrdinalIgnoreCase)?path:"/";
}

public sealed class SessionStatus
{
 public string? Failure{get;private set;}
 public event Action? Changed;
 public void Reject(RuleViolation failure){if(!SessionErrors.Is(failure)||Failure is not null)return;Failure=failure.Code;Changed?.Invoke();}
}
