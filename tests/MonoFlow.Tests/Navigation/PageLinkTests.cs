using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed class PageLinkTests
{
 [Theory]
 [InlineData(null,"/xiaoyi")]
 [InlineData("","/xiaoyi")]
 [InlineData("/","/")]
 [InlineData("/xiaoyi/21e04ca1-a604-4ec2-a315-6daa1eb39ed6","/xiaoyi/21e04ca1-a604-4ec2-a315-6daa1eb39ed6")]
 [InlineData("/orders/21e04ca1-a604-4ec2-a315-6daa1eb39ed6?tab=files","/orders/21e04ca1-a604-4ec2-a315-6daa1eb39ed6?tab=files")]
 [InlineData("https://elsewhere.example/path","/xiaoyi")]
 [InlineData("//elsewhere.example/path","/xiaoyi")]
 [InlineData("/\\elsewhere.example/path","/xiaoyi")]
 [InlineData("/auth/logout","/xiaoyi")]
 [InlineData("/login?returnUrl=/login","/xiaoyi")]
 public void Links_preserve_local_destination_and_phone_login_return(string? target,string expected)
 {
  const string site="https://business.example:8443/";
  Assert.Equal(site.TrimEnd('/')+expected,PageLink.CreateUrl(site,target));
  Assert.Equal(site.TrimEnd('/')+SessionLifetime.LoginUrl(expected),PageLink.CreateUrl(site,target,login:true));
 }
 [Fact]public void Non_http_origins_are_rejected()=>Assert.Throws<ArgumentException>(()=>PageLink.CreateUrl("file:///tmp/","/xiaoyi"));
}
