using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace MonoFlow.Web.Components.Agent;

// 继承基础组件的渲染；空 Razor 子类会覆盖它，导致正常历史也显示为空白。
public sealed class AgentErrorBoundary : ErrorBoundary
{
 [Inject] public ILogger<AgentErrorBoundary> Logger { get; set; } = null!;
 [Parameter] public string? Context { get; set; }
 string? previousContext;

 protected override void OnParametersSet()
 {
  if(previousContext!=Context){previousContext=Context;Recover();}
 }

 protected override Task OnErrorAsync(Exception exception)
 {
  Logger.LogError(exception,"小易回复区域渲染失败 {Context}",Context);
  return Task.CompletedTask;
 }
}
