using System.Reflection;
using System.Text.Json;
using MonoFlow.Application;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentIntegerTests
{
 static object? Read(string json)=>typeof(AgentService).GetMethod("ReadInteger",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[JsonDocument.Parse(json).RootElement,"$.offset"]);
 [Theory][InlineData("1")][InlineData("\"1\"")]
 public void Integers_preserve_the_exact_value(string json)=>Assert.Equal(1L,Read(json));
 [Theory][InlineData("null")][InlineData("1.5")][InlineData("\"1.5\"")][InlineData("{}")][InlineData("9223372036854775808")][InlineData("\"\"")]
 public void Invalid_integers_report_the_field_without_coercion(string json){var ex=Assert.Throws<TargetInvocationException>(()=>Read(json)).InnerException!;Assert.Equal("ToolArgumentsException",ex.GetType().Name);Assert.Equal("$.offset",ex.GetType().GetProperty("Path")!.GetValue(ex));}
}
