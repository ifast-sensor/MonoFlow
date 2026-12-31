using Microsoft.AspNetCore.Components.Forms;
namespace MonoFlow.Web;

// The caller releases this input only after it no longer needs the browser streams.
public sealed record FileSelectionBatch(string InputId,IReadOnlyList<IBrowserFile> Files);
