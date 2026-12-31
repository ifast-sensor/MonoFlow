using MonoFlow.Domain;
using System.Net;
using Xunit;
namespace MonoFlow.Tests;

// The guard runs on every model request, so its job is narrow by design: refuse the cloud metadata service and keep
// every address a self-hosted model legitimately lives on. Resolved addresses are also checked at socket creation.
public sealed class ModelEndpointGuardTests
{
    [Theory]
    [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1")]
    [InlineData("http://localhost:1234/v1")]
    [InlineData("http://127.0.0.1:8000/v1")]
    [InlineData("http://[::ffff:127.0.0.1]:8000/v1")]
    [InlineData("http://[::ffff:192.168.1.20]:8000/v1")]
    [InlineData("http://192.168.1.20:11434/v1")]
    [InlineData("http://10.0.0.5:8080/v1")]
    [InlineData("https://model.example/v1")]
    public void KeepsEveryAddressASelfHostedModelCanUse(string url)
        => Assert.Equal(ModelEndpointEdit.NormalizeUrl(url),ModelEndpointGuard.NormalizedUrl(url));

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://169.254.1.1/v1")]
    [InlineData("http://100.100.100.200/latest/meta-data/")]
    [InlineData("http://[::ffff:169.254.169.254]/v1")]
    [InlineData("http://[::ffff:100.100.100.200]/v1")]
    [InlineData("http://metadata.google.internal/v1")]
    [InlineData("http://Metadata./v1")]
    [InlineData("http://instance-data.ec2.internal/v1")]
    [InlineData("http://[fd00:ec2::2024]/v1")]
    public void RefusesACloudMetadataAddressAndNamesTheHost(string url)
    {
        var error=Assert.Throws<RuleViolation>(()=>ModelEndpointGuard.NormalizedUrl(url));
        Assert.Equal("model_endpoint_metadata",error.Code);
        Assert.Contains("元数据服务",error.Message);
        Assert.Contains("https://dashscope.aliyuncs.com",error.Message);
    }

    [Fact]
    public void KeepsTheExistingRejectionOfMalformedAddresses()
        => Assert.Throws<RuleViolation>(()=>ModelEndpointGuard.NormalizedUrl("ftp://model.example/v1"));

    [Fact]
    public void ReadsTheLinkLocalRangeRatherThanOneAddress()
    {
        Assert.True(IPAddress.TryParse("169.254.169.254",out _));
        var error=Assert.Throws<RuleViolation>(()=>ModelEndpointGuard.NormalizedUrl("http://169.254.255.254/v1"));
        Assert.Equal("model_endpoint_metadata",error.Code);
    }
}
