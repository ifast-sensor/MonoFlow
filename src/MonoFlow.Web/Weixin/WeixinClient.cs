using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public sealed class WeixinOfflineException:Exception;
public sealed partial class WeixinClient(HttpClient http,IDataProtectionProvider protection)
{
 public const string DefaultEndpoint="https://ilinkai.weixin.qq.com";
 static readonly object BaseInfo=new{channel_version="3.0.1/monoflow",bot_agent="MonoFlow/1"};
 readonly IDataProtector secrets=protection.CreateProtector("MonoFlow.PersonalWeixin.v1");
 public string Seal(string value)=>secrets.Protect(value);
 public string Open(string value)=>secrets.Unprotect(value);
 internal static string Field(JsonElement obj,string name)=>obj.ValueKind==JsonValueKind.Object&&obj.TryGetProperty(name,out var field)&&field.ValueKind is JsonValueKind.String or JsonValueKind.Number?field.ToString():"";
 internal static Uri Trusted(string url,bool media=false){
  if(!Uri.TryCreate(url,UriKind.Absolute,out var uri)||uri.Scheme!="https"||!uri.IsDefaultPort||uri.UserInfo.Length!=0||
     !(media?uri.IdnHost.EndsWith(".cdn.weixin.qq.com",StringComparison.Ordinal):uri.IdnHost.EndsWith(".weixin.qq.com",StringComparison.Ordinal)))
   throw new RuleViolation("微信返回了无效的服务地址。");
  return uri;
 }
 async Task<JsonElement> Request(string endpoint,string path,object? body,string? credential,CancellationToken ct,bool readJson=true){
  using var request=new HttpRequestMessage(body is null?HttpMethod.Get:HttpMethod.Post,new Uri(Trusted(endpoint),"/ilink/bot/"+path));
  request.Headers.Add("iLink-App-Id","bot");request.Headers.Add("iLink-App-ClientVersion","196609");
  if(body is not null){
   // iLink rejects chunked JSON with HTTP 412. Buffer the small control payload to send its byte length.
   request.Content=JsonContent.Create(body);
   await request.Content.LoadIntoBufferAsync();
   request.Headers.Add("AuthorizationType","ilink_bot_token");
   var uin=BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)).ToString(CultureInfo.InvariantCulture);
   request.Headers.Add("X-WECHAT-UIN",Convert.ToBase64String(Encoding.ASCII.GetBytes(uin)));
  }
  if(credential is not null){
   try{request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",Open(credential));}
   catch(CryptographicException){throw new WeixinOfflineException();}
  }
  using var response=await http.SendAsync(request,ct);
  if(credential is not null&&response.StatusCode==System.Net.HttpStatusCode.Unauthorized)throw new WeixinOfflineException();
  response.EnsureSuccessStatusCode();
  if(!readJson)return default;
  JsonElement json;
  try{json=await response.Content.ReadFromJsonAsync<JsonElement>(ct);}
  catch(JsonException ex){throw new HttpRequestException("微信返回了无效的响应。",ex);}
  if(json.ValueKind!=JsonValueKind.Object)throw new HttpRequestException("微信返回了无效的响应。");
  if(Field(json,"ret")=="-14"||Field(json,"errcode")=="-14")throw new WeixinOfflineException();
  if(Field(json,"ret") is not ("" or "0")||Field(json,"errcode") is not ("" or "0"))throw new HttpRequestException("微信接口暂未接受请求。");
  return json;
 }
 public Task<JsonElement> GetQrAsync(CancellationToken ct)=>Request(DefaultEndpoint,"get_bot_qrcode?bot_type=3",new{local_token_list=Array.Empty<string>()},null,ct);
 public Task<JsonElement> StatusAsync(string endpoint,string qr,string pin,CancellationToken ct)=>Request(endpoint,"get_qrcode_status?qrcode="+Uri.EscapeDataString(qr)+(pin.Length==0?"":"&verify_code="+Uri.EscapeDataString(pin)),null,null,ct);
 public Task<JsonElement> UpdatesAsync(WeixinBinding b,CancellationToken ct)=>Request(b.Endpoint,"getupdates",new{get_updates_buf=b.Cursor,base_info=BaseInfo},b.Credential,ct);
 internal async Task<string> TypingTicketAsync(WeixinBinding binding,string context,CancellationToken ct)
 {
  var response=await Request(binding.Endpoint,"getconfig",new{ilink_user_id=binding.Peer,context_token=context,base_info=BaseInfo},binding.Credential,ct);
  return Field(response,"typing_ticket");
 }
 internal Task SetTypingAsync(WeixinBinding binding,string ticket,bool typing,CancellationToken ct)
  =>Request(binding.Endpoint,"sendtyping",new{ilink_user_id=binding.Peer,typing_ticket=ticket,status=typing?1:2,base_info=BaseInfo},binding.Credential,ct,readJson:false);
 public Task SendAsync(WeixinBinding b,string context,string id,object item,CancellationToken ct)=>Request(b.Endpoint,"sendmessage",new{base_info=BaseInfo,msg=new{from_user_id="",to_user_id=b.Peer,client_id=id,context_token=context,message_type=2,message_state=2,item_list=new[]{item}}},b.Credential,ct);
 public Task TextAsync(WeixinBinding b,string context,Guid id,string text,CancellationToken ct)=>SendAsync(b,context,id.ToString("N"),new{type=1,text_item=new{text}},ct);
}
