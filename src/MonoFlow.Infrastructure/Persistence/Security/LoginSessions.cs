using Dapper;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal static class LoginSessionSql
{
 internal const string UserActive="u.id=@userId AND u.security_version=@version AND u.active AND u.deleted_at IS NULL AND (u.customer_id IS NULL OR EXISTS(SELECT 1 FROM customers c WHERE c.company_id=u.company_id AND c.id=u.customer_id AND c.active))";
 internal const string Read="SELECT s.expires_at FROM login_sessions s JOIN users u ON u.id=s.user_id WHERE s.id=@id AND s.user_id=@userId AND s.security_version=@version AND s.revoked_at IS NULL AND "+UserActive;
}

public sealed partial class AuthenticationService
{
 public async Task CreateSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires)
 {
  using var operation=db.EnterOperation();await using var c=await db.Source.OpenConnectionAsync();
  if(await c.ExecuteAsync("INSERT INTO login_sessions(id,user_id,security_version,expires_at) SELECT @id,u.id,@version,@expires FROM users u WHERE "+LoginSessionSql.UserActive,new{id,userId,version,expires})!=1)throw SessionErrors.Revoked();
  await c.ExecuteAsync("DELETE FROM login_sessions WHERE expires_at<clock_timestamp()-interval '1 day'");
 }
 public async Task<DateTimeOffset?> SessionExpiryAsync(Guid id,Guid userId,long version)
 {
  using var operation=db.EnterOperation();await using var c=await db.Source.OpenConnectionAsync();
  var expires=await c.QuerySingleOrDefaultAsync<DateTime?>(LoginSessionSql.Read,new{id,userId,version});
  return expires is {} utc?new DateTimeOffset(utc):null;
 }
 public async Task<DateTimeOffset?> RenewSessionAsync(Guid id,Guid userId,long version,DateTimeOffset expires)
 {
  using var operation=db.EnterOperation();await using var c=await db.Source.OpenConnectionAsync();
  var renewed=await c.QuerySingleOrDefaultAsync<DateTime?>("UPDATE login_sessions s SET expires_at=GREATEST(s.expires_at,@expires) FROM users u WHERE u.id=s.user_id AND s.id=@id AND s.user_id=@userId AND s.security_version=@version AND s.revoked_at IS NULL AND s.expires_at>clock_timestamp() AND "+LoginSessionSql.UserActive+" RETURNING s.expires_at",new{id,userId,version,expires});
  return renewed is {} utc?new DateTimeOffset(utc):null;
 }
 public async Task RevokeSessionAsync(Guid id,Guid userId)
 {
  using var operation=db.EnterOperation();await using var c=await db.Source.OpenConnectionAsync();
  await c.ExecuteAsync("UPDATE login_sessions SET revoked_at=COALESCE(revoked_at,clock_timestamp()) WHERE id=@id AND user_id=@userId",new{id,userId});
 }
}

internal sealed partial class Workspace
{
 // Pure queries validate the session in their consistent snapshot. Writes hold both rows:
 // password changes/logout must finish before validation or wait for the operation to commit.
 public async Task<DateTimeOffset?> LoginSessionExpiryAsync(Guid id,Guid userId,long version)
 {
  var expires=await One<DateTime?>(LoginSessionSql.Read+(readOnly?"":" FOR SHARE OF u,s"),new{id,userId,version});
  return expires is {} utc?new DateTimeOffset(utc):null;
 }
}
