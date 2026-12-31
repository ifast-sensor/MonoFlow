using System.Text;
using System.Text.Json;
namespace MonoFlow.Application;

// Definition content only; protocol wrappers, messages and images belong to the request budget.
internal readonly record struct AgentToolFootprint(int Count,int NameBytes,int DescriptionBytes,int SchemaBytes)
{
 public int TotalBytes=>NameBytes+DescriptionBytes+SchemaBytes;
 public static AgentToolFootprint Measure(IEnumerable<AgentTool> tools)
 {
  var count=0;var names=0;var descriptions=0;var schemas=0;
  foreach(var tool in tools){
   count++;names+=Encoding.UTF8.GetByteCount(tool.Name);descriptions+=Encoding.UTF8.GetByteCount(tool.Description);
   schemas+=JsonSerializer.SerializeToUtf8Bytes(tool.Schema,AgentService.ContextJson).Length;
  }
  return new(count,names,descriptions,schemas);
 }
}
