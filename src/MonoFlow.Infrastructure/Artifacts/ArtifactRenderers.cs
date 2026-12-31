using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
// One service reports the formats this build can actually produce. A renderer that cannot load its own
// assets stays out of the list, so the model is never offered a format the deployment cannot honour.
public sealed class ArtifactRenderers(IEnumerable<IArtifactRenderer> inner):IArtifactRenderer,IDisposable
{
 readonly IArtifactRenderer[] renderers=inner.OrderBy(r=>r.Engine,StringComparer.Ordinal).ToArray();
 public string Engine=>string.Join("+",renderers.Select(r=>r.Engine));
 public IReadOnlyList<string> Formats=>[..renderers.SelectMany(r=>r.Formats).Distinct().OrderBy(f=>f,StringComparer.Ordinal)];
 public byte[] Render(string format,string layout,ArtifactSnapshot snapshot)
 {
  var renderer=renderers.FirstOrDefault(r=>r.Formats.Contains(format));
  if(renderer is null)throw new RuleViolation("当前构建不支持该产物格式。");
  return renderer.Render(format,layout,snapshot);
 }
 public void Dispose(){foreach(var renderer in renderers)if(renderer is IDisposable disposable)disposable.Dispose();}
}
