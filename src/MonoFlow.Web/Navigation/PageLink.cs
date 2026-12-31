using QRCoder;
namespace MonoFlow.Web;

// Ordinary page links only. Authentication remains with the receiving browser.
public static class PageLink
{
 public static string CreateUrl(string baseUri,string? target,bool login=false)
 {
  var site=new Uri(baseUri,UriKind.Absolute);
  if(site.Scheme is not("https" or "http"))throw new ArgumentException("An HTTP site address is required.",nameof(baseUri));
  var path=SessionLifetime.LocalReturnUrl(target);
  if(path=="/"&&target!="/")path="/xiaoyi";
  if(login)path=SessionLifetime.LoginUrl(path);
  return new Uri(new Uri(site.GetLeftPart(UriPartial.Authority)),path).AbsoluteUri;
 }
 public static string CreateQrImage(string url)
 {
  using var data=QRCodeGenerator.GenerateQrCode(url,QRCodeGenerator.ECCLevel.M);
  using var image=new PngByteQRCode(data);
  return "data:image/png;base64,"+Convert.ToBase64String(image.GetGraphic(8));
 }
}
