using System.Net;
using System.Net.Sockets;
namespace MonoFlow.Domain;

/// <summary>
/// A model base address is typed by an administrator, but the request leaves from the server's own network identity,
/// so an address naming a cloud metadata service would hand the instance's temporary credentials to whoever reads the
/// response. Only that one class of address is refused: loopback and private LAN hosts stay valid, because a model
/// served on the same machine or the same VLAN by Ollama or llama.cpp is a supported deployment the app must keep.
/// </summary>
public static class ModelEndpointGuard
{
    // The names each major provider resolves inside a cloud instance; the bare "metadata" covers the search-domain form.
    static readonly IReadOnlySet<string> MetadataHostnames=new HashSet<string>(new[]{"metadata","metadata.google.internal","metadata.goog","instance-data.ec2.internal","metadata.tencentyun.com","metadata.aws"},StringComparer.OrdinalIgnoreCase);
    /// <summary>The one way to turn a stored base address into a request endpoint: normalise, then refuse a metadata host.</summary>
    public static string NormalizedUrl(string baseUrl)
    {
        var url=ModelEndpointEdit.NormalizeUrl(baseUrl);AssertModelHost(url);return url;
    }
    public static void AssertModelHost(string url)
    {
        if(!Uri.TryCreate(url,UriKind.Absolute,out var uri))return; // NormalizeUrl already refused anything unparsable.
        var host=uri.Host.TrimEnd('.');
        if(uri.HostNameType==UriHostNameType.Dns&&MetadataHostnames.Contains(host))throw Refused(host);
        if(!IPAddress.TryParse(host,out var ip))return;
        AssertAddress(ip);
    }
    public static void AssertAddress(IPAddress ip)
    {
        if(ip.IsIPv4MappedToIPv6)ip=ip.MapToIPv4();
        var bytes=ip.GetAddressBytes();
        if(ip.AddressFamily==AddressFamily.InterNetwork&&(IsLinkLocalIPv4(bytes)||IsAlibabaMetadata(bytes))||
           ip.AddressFamily==AddressFamily.InterNetworkV6&&(ip.IsIPv6LinkLocal||IsAwsIpv6Metadata(bytes)))throw Refused(ip.ToString());
    }
    static bool IsLinkLocalIPv4(byte[] b)=>b[0]==169&&b[1]==254;
    static bool IsAlibabaMetadata(byte[] b)=>b.SequenceEqual(new byte[]{100,100,100,200});
    // fd00:ec2::2024 is the IPv6 endpoint of the same metadata service.
    static bool IsAwsIpv6Metadata(byte[] b)=>b.SequenceEqual(IPAddress.Parse("fd00:ec2::2024").GetAddressBytes());
    static RuleViolation Refused(string host)=>new($"模型基础地址 {host} 指向云服务器元数据服务，系统不会向它发起请求。请改为模型服务自身的地址，例如 https://dashscope.aliyuncs.com/compatible-mode/v1。","model_endpoint_metadata");
}
