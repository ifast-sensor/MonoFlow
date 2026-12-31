using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using MonoFlow.Domain;
using Sessions=MonoFlow.Application.IAuthenticationService;
namespace MonoFlow.Web;

public static class SessionEndpoints
{
 public static void ConfigureCookie(CookieAuthenticationOptions options)
 {
  options.ExpireTimeSpan=SessionLifetime.Duration;options.SlidingExpiration=false;
  options.Events.OnValidatePrincipal=async context=>{
   try{await SessionLifetime.ValidateAsync(SessionLifetime.Identity(context.Principal!),context.HttpContext.RequestServices.GetRequiredService<Sessions>());}
   catch(RuleViolation ex)when(SessionErrors.Is(ex)){context.RejectPrincipal();await context.HttpContext.SignOutAsync();}
  };
  options.Events.OnRedirectToLogin=context=>{
   if(IsDataRequest(context.Request))context.Response.StatusCode=401;
   else context.Response.Redirect(SessionLifetime.LoginUrl(context.Request.PathBase+context.Request.Path+context.Request.QueryString));
   return Task.CompletedTask;
  };
  options.Events.OnRedirectToAccessDenied=context=>{context.Response.StatusCode=403;return Task.CompletedTask;};
 }
 static bool IsDataRequest(HttpRequest request)=>request.Path.StartsWithSegments("/auth/session")||request.Path.StartsWithSegments("/files")||request.Path.StartsWithSegments("/media")||request.Path.StartsWithSegments("/_blazor");
 public static void MapSessions(this WebApplication app)
 {
  app.MapPost("/auth/login",async(HttpContext context,IAntiforgery antiforgery,Sessions auth)=>{
   if(!await ValidForm(context,antiforgery))return Results.BadRequest();
   var form=await context.Request.ReadFormAsync();var destination=SessionLifetime.LocalReturnUrl(form["returnUrl"]);
   var account=await auth.LoginAsync(form["login"].ToString(),form["password"].ToString());
   if(account is null)return Results.LocalRedirect(SessionLifetime.LoginUrl(destination)+"&failed=1");
   var remember=form["remember"]=="true";
   var identity=new AgentRunIdentity(account.Value.Id,account.Value.Version){ExpiresAt=NewExpiry(remember)};
   await auth.CreateSessionAsync(identity.SessionId,identity.UserId,identity.SessionVersion,identity.ExpiresAt);
   if(context.User.Identity?.IsAuthenticated==true){var old=SessionLifetime.Identity(context.User);await auth.RevokeSessionAsync(old.SessionId,old.UserId);}
   await SignIn(context,identity,account.Value.Name,remember);return Results.LocalRedirect(destination);
  }).RequireRateLimiting("login");
  app.MapPost("/auth/logout",async(HttpContext context,IAntiforgery antiforgery,Sessions auth)=>{
   if(!await ValidForm(context,antiforgery))return Results.BadRequest();
   if(context.User.Identity?.IsAuthenticated==true){var identity=SessionLifetime.Identity(context.User);await auth.RevokeSessionAsync(identity.SessionId,identity.UserId);}
   await context.SignOutAsync();return Results.LocalRedirect("/login");
  });
  app.MapPost("/auth/session",async(HttpContext context,IAntiforgery antiforgery,Sessions auth,AgentRunService runs)=>{
   context.Response.Headers.CacheControl="no-store";
   try{
    var identity=await SessionLifetime.ValidateAsync(SessionLifetime.Identity(context.User),auth);var form=await context.Request.ReadFormAsync();
    // A tab from a previous login must never renew or adopt another browser identity.
    if(!Guid.TryParse(form["sessionId"],out var expected)||expected!=identity.SessionId)return Results.Unauthorized();
    if(!await ValidForm(context,antiforgery))return Results.BadRequest();
    var remember=(await context.AuthenticateAsync()).Properties?.IsPersistent==true;
    // Remembered sessions expire 30 days after login; activity must not extend them indefinitely.
    if(!remember&&(form["active"]=="true"||runs.HasRunningSession(identity.SessionId))&&identity.ExpiresAt<=DateTimeOffset.UtcNow+SessionLifetime.Duration-SessionLifetime.RenewalInterval){
     var expires=await auth.RenewSessionAsync(identity.SessionId,identity.UserId,identity.SessionVersion,NewExpiry());
     if(expires is null)throw SessionErrors.Revoked();identity=identity with{ExpiresAt=expires.Value};
    }
    // Another tab may already have renewed the server lease. Keep this cookie in sync too.
    if(identity.ExpiresAt>SessionLifetime.Read(context.User))await SignIn(context,identity,context.User.FindFirstValue(ClaimTypes.Name)??"",remember);
    return Results.Ok(new{expiresAt=identity.ExpiresAt});
   }catch(RuleViolation ex)when(SessionErrors.Is(ex)){return Results.Unauthorized();}
  }).RequireAuthorization();
 }
 static DateTimeOffset NewExpiry(bool remember=false)=>DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.Add(remember?SessionLifetime.RememberedDuration:SessionLifetime.Duration).ToUnixTimeSeconds());
 static Task SignIn(HttpContext context,AgentRunIdentity identity,string name,bool remember)=>context.SignInAsync(SessionLifetime.Principal(identity,name),new AuthenticationProperties{IssuedUtc=DateTimeOffset.UtcNow,ExpiresUtc=identity.ExpiresAt,IsPersistent=remember,AllowRefresh=false});
 static async Task<bool> ValidForm(HttpContext context,IAntiforgery antiforgery)
 {try{await antiforgery.ValidateRequestAsync(context);return true;}catch(AntiforgeryValidationException){return false;}}
}
