using System.Reflection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed class PasswordChangeTests
{
 [Theory][InlineData("admin123")][InlineData(" admin123 ")]
 public async Task Existing_short_password_reaches_verification_without_being_trimmed(string current)
 {
  var (service,db)=Create(current);
  await service.ChangePasswordAsync(current,"new-long-password");
  Assert.Equal(current,db.Received);Assert.True(Passwords.Verify("new-long-password",db.Hash));
 }
 [Fact]public async Task Incorrect_short_password_is_rejected_by_verification()
 {
  var (service,db)=Create("admin123");var before=db.Hash;
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>service.ChangePasswordAsync("wrong","new-long-password"));
  Assert.Equal("当前密码不正确。",error.Message);Assert.Equal("wrong",db.Received);Assert.Equal(before,db.Hash);
 }
 [Theory][InlineData("")][InlineData("short")]
 public async Task New_password_policy_still_applies(string next)
 {
  var (service,db)=Create("admin123");
  Assert.Contains("至少 12 位",(await Assert.ThrowsAsync<RuleViolation>(()=>service.ChangePasswordAsync("admin123",next))).Message);
  Assert.Null(db.Received);
 }
 [Fact]public async Task Empty_or_oversized_current_password_does_not_reach_storage()
 {
  var (service,db)=Create("admin123");
  Assert.Equal("请输入当前密码。",(await Assert.ThrowsAsync<RuleViolation>(()=>service.ChangePasswordAsync("","new-long-password"))).Message);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.ChangePasswordAsync(new string('x',129),"new-long-password"));
  Assert.Null(db.Received);
 }
 [Fact]public async Task Unchanged_or_oversized_new_password_is_still_rejected()
 {
  var (service,db)=Create("existing-long-password");
  await Assert.ThrowsAsync<RuleViolation>(()=>service.ChangePasswordAsync("existing-long-password","existing-long-password"));
  await Assert.ThrowsAsync<RuleViolation>(()=>service.ChangePasswordAsync("existing-long-password",new string('x',129)));
  Assert.Null(db.Received);
 }
 static (WorkspaceService,PasswordWorkspace) Create(string password)
 {
  var workspace=DispatchProxy.Create<IWorkspace,PasswordWorkspace>();var db=(PasswordWorkspace)workspace;
  db.Hash=Passwords.Hash(password);
  return (new(new User(),new Unit(workspace)),db);
 }
 sealed class User:ICurrentUser{public Task<Guid> GetIdAsync()=>Task.FromResult(Guid.Parse("13946c7f-dfe6-40c7-9e09-0a7dfe57a42f"));}
 sealed class Unit(IWorkspace db):IUnitOfWork
 {
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>action(db);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>throw new NotSupportedException();
 }
 public class PasswordWorkspace:DispatchProxy
 {
  public string Hash="";
  public string? Received;
  protected override object? Invoke(MethodInfo? method,object?[]? args)=>method!.Name switch
  {
   nameof(IWorkspace.ActorAsync)=>Task.FromResult(new Actor((Guid)args![0]!,Guid.NewGuid(),"Admin",true,[])),
   nameof(IWorkspace.ChangePasswordAsync)=>Change((string)args![1]!, (string)args[2]!),
   _=>throw new NotSupportedException(method.Name)
  };
  Task Change(string current,string next)
  {
   Received=current;
   if(!Passwords.Verify(current,Hash))throw new RuleViolation("当前密码不正确。");
   Hash=Passwords.Hash(next);return Task.CompletedTask;
  }
 }
}
