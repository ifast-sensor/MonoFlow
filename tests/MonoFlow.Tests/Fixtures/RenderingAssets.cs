using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using MonoFlow.Web;
using Microsoft.JSInterop;
namespace MonoFlow.Tests;

internal static class RenderingAssets
{
 internal sealed class UnsupportedModule:IJSObjectReference
 {
  public ValueTask<T> InvokeAsync<T>(string identifier,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string identifier,CancellationToken token,object?[]? args)=>InvokeAsync<T>(identifier,args);
  public ValueTask DisposeAsync()=>ValueTask.CompletedTask;
 }
 internal static IServiceCollection AddTestWebAssets(this IServiceCollection services)=>services
  .AddSingleton<IWebHostEnvironment>(new Host()).AddMemoryCache().AddSingleton<WebAssetVersions>();
 sealed class Host:IWebHostEnvironment
 {
  public string ApplicationName{get;set;}="MonoFlow.Tests";
  public string EnvironmentName{get;set;}="Testing";
  public string ContentRootPath{get;set;}="";
  public string WebRootPath{get;set;}="";
  public IFileProvider ContentRootFileProvider{get;set;}=new NullFileProvider();
  public IFileProvider WebRootFileProvider{get;set;}=new NullFileProvider();
 }
}
