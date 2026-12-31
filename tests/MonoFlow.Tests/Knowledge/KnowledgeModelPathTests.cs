using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed class KnowledgeModelPathTests
{
    [Fact]
    public void Relative_models_follow_the_executable_and_absolute_configuration_is_preserved()
    {
        const string relative = "models/embedding/model.onnx";
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "models", "embedding", "model.onnx"), KnowledgeModelPaths.Resolve(relative));
        var absolute = Path.Combine(Path.GetTempPath(), "external-models", "model.onnx");
        Assert.Equal(absolute, KnowledgeModelPaths.Resolve(absolute));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Empty_configuration_stays_unconfigured(string? value) => Assert.Null(KnowledgeModelPaths.Resolve(value));
}
