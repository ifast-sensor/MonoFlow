namespace MonoFlow.Domain;
public static class ProductUnits
{
 public static IReadOnlyList<string> All{get;}=Array.AsReadOnly(new[]{"台","只","块","件","套","个","瓶","根","米","箱","包","项","次","人天","小时"});
 public static bool Contains(string unit)=>All.Contains(unit,StringComparer.Ordinal);
}
public static class AgentOperationLimits
{
 public const int MaximumSteps=32;
 public const int MaximumPayloadCharacters=300000;
}
