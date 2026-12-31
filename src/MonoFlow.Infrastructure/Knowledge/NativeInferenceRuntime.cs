using Microsoft.ML.OnnxRuntime;
namespace MonoFlow.Infrastructure;
// Configure the process before the first native ORT environment/session, including OCR workers.
internal static class NativeInferenceRuntime
{
 static readonly Lazy<bool> Initialized=new(()=>{Environment.SetEnvironmentVariable("ORT_DISABLE_TELEMETRY","1");OrtEnv.Instance().DisableTelemetryEvents();return true;});
 public static void EnsureInitialized()=>_=Initialized.Value;
}
