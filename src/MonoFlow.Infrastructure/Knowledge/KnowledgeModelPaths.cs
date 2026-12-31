namespace MonoFlow.Infrastructure;

internal static class KnowledgeModelPaths
{
    // Model locations follow the executable, independent of the launch directory.
    internal static string? Resolve(string? path) => string.IsNullOrWhiteSpace(path)
        ? null
        : Path.GetFullPath(path, AppContext.BaseDirectory);
}
