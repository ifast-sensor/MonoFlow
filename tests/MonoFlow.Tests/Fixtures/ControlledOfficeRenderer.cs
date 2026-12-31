using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
namespace MonoFlow.Tests;
internal sealed class ControlledOfficeRenderer : IOfficeTemplateRenderer
{
 public string Engine {get;set;}=new OfficeTemplateRenderer().Engine;
 public bool Fail;
 public Func<Task>? During;
 public byte[] Render(string format,string kind,byte[] source,TemplateMapping mapping,OfficeRenderData data)
 {
  During?.Invoke().GetAwaiter().GetResult();
  if(Fail)throw new RuleViolation("文件生成失败");
  return new OfficeTemplateRenderer().Render(format,kind,source,mapping,data);
 }
}
