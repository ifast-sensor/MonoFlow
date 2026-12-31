using System.Text.Json;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentPreviewValuesTests
{
 [Theory]
 [InlineData("{\"minimum\":1.000000,\"unitPrice\":100.000000}","{\"unitPrice\":100,\"minimum\":1}",true)]
 [InlineData("{\"unitPrice\":100.000001}","{\"unitPrice\":100}",false)]
 [InlineData("[1,2]","[2,1]",false)]
 [InlineData("{\"active\":false}","{\"active\":null}",false)]
 public void Diff_preserves_real_changes_and_ignores_storage_scale(string before,string after,bool equal){using var left=JsonDocument.Parse(before);using var right=JsonDocument.Parse(after);Assert.Equal(equal,AgentPreviewValues.Equal(left.RootElement,right.RootElement));}
}
