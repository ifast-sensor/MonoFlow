namespace MonoFlow.Tests;
// Keep all generated databases, including failing fixtures, for manual inspection.
internal static class TestDatabaseRetention
{
 public static bool Enabled=>System.Environment.GetEnvironmentVariable("MONOFLOW_KEEP_TEST_DATABASES")=="1";
}
