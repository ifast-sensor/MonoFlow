using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public sealed partial class WeixinClient
{
 const string Cdn="https://novac2c.cdn.weixin.qq.com/c2c";
 internal static IEnumerable<JsonElement> Items(JsonElement message)=>message.TryGetProperty("item_list",out var items)&&items.ValueKind==JsonValueKind.Array?items.EnumerateArray():[];
 internal static string MessageText(JsonElement message)=>string.Join("\n",Items(message).Select(i=>i.TryGetProperty("text_item",out var t)||i.TryGetProperty("voice_item",out t)?Field(t,"text"):"").Where(t=>t.Length>0));
 // Keep the existing per-file limit as the total plaintext budget for one incoming message.
 internal const int MessageBytes=FileUploadLimits.MaximumBytes;
 internal sealed class IncomingFiles:IDisposable
 {
  readonly List<StagedUploadFile> staged=[];
  public List<ConversationUpload> Uploads{get;}=[];
  public void Add(Guid id,StagedUploadFile file,bool photo){
   staged.Add(file);
   string name=file.Name;
   if(photo){
    using var stream=File.OpenRead(file.Path);Span<byte> signature=stackalloc byte[4];
    if(stream.ReadAtLeast(signature,4,false)==4&&signature.SequenceEqual(new byte[]{137,80,78,71}))name="微信图片.png";
   }
   Uploads.Add(new(id,name,file.Size,file.Sha256,()=>File.OpenRead(file.Path)));
  }
  public void Dispose(){foreach(var file in staged)FileUploadStaging.Delete(file);}
 }
 internal async Task<IncomingFiles> FilesAsync(JsonElement message,Guid turn,CancellationToken ct){
  var result=new IncomingFiles();
  try{
   long remaining=MessageBytes;
   foreach(var item in Items(message)){
    var photo=item.TryGetProperty("image_item",out var attachment);
    if(!photo&&!item.TryGetProperty("file_item",out attachment))continue;
    if(result.Uploads.Count>=FileUploadLimits.MessageFiles||!attachment.TryGetProperty("media",out var media))throw new RuleViolation("附件数量超限或文件信息缺失，请重新发送。");
    var name=photo?"微信图片.jpg":Field(attachment,"file_name");
    var url=Field(media,"full_url");
    if(url.Length==0)url=Cdn+"/download?encrypted_query_param="+Uri.EscapeDataString(Field(media,"encrypt_query_param"));
    // ResponseHeadersRead ends HttpClient's timeout at the headers. Keep the same budget through staging.
    using var download=CancellationTokenSource.CreateLinkedTokenSource(ct);
    download.CancelAfter(http.Timeout);
    using var response=await http.GetAsync(Trusted(url,true),HttpCompletionOption.ResponseHeadersRead,download.Token);
    if(response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone or System.Net.HttpStatusCode.Forbidden)throw new RuleViolation("微信文件已不可用，请重新发送。");
    response.EnsureSuccessStatusCode();
    if(remaining<=0||response.Content.Headers.ContentLength>(remaining/16+1)*16)throw TooLarge();
    await using var input=await response.Content.ReadAsStreamAsync(download.Token);
    using var aes=Aes.Create();aes.Key=MediaKey(Field(attachment,"aeskey"),Field(media,"aes_key"));aes.Mode=CipherMode.ECB;
    using var decryptor=aes.CreateDecryptor();using var plain=new CryptoStream(input,decryptor,CryptoStreamMode.Read);
    var id=new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{turn:N}/{result.Uploads.Count}")).AsSpan(0,16));
    var file=await FileUploadStaging.StageBoundedAsync(name,MediaReader(plain),remaining,download.Token);
    result.Add(id,file,photo);remaining-=file.Size;
   }
   return result;
  }catch(RuleViolation ex)when(ex.Code=="upload_size_limit"){result.Dispose();throw TooLarge();}
  catch(Exception ex)when(ex is CryptographicException or FormatException){result.Dispose();throw new RuleViolation("微信文件无法解密，请重新发送。");}
  catch{result.Dispose();throw;}
 }
 // Only the response read is a network operation. Staging and reopening local files keep their own errors.
 static FileUploadStaging.ReadChunk MediaReader(Stream source)=>async (buffer,token)=>{
  try{return await source.ReadAsync(buffer,token);}
  catch(IOException ex){
   token.ThrowIfCancellationRequested();
   throw new HttpRequestException("微信附件下载中断。",ex);
  }
 };
 static RuleViolation TooLarge()=>new("单条微信消息的附件合计不能超过 50 MiB，请分条发送。");
 static byte[] MediaKey(string hex,string base64){
  var key=hex.Length==0?Convert.FromBase64String(base64):Convert.FromHexString(hex);
  if(key.Length==32)key=Convert.FromHexString(Encoding.ASCII.GetString(key));
  if(key.Length!=16)throw new FormatException();
  return key;
 }
 internal async Task FileAsync(WeixinBinding b,string context,Guid id,string filename,Stream source,Func<Task<Guid>> authorize,CancellationToken ct){
  var size=source.Length;
  if(size is 0 or >FileUploadLimits.MaximumBytes)throw new RuleViolation("请在易单下载此文件。");
  var key=RandomNumberGenerator.GetBytes(16);var hex=Convert.ToHexString(key).ToLowerInvariant();
  var filekey=Guid.NewGuid().ToString("N");using var aes=Aes.Create();aes.Key=key;
  aes.Mode=CipherMode.ECB;
  var encryptedSize=aes.GetCiphertextLengthEcb(checked((int)size),PaddingMode.PKCS7);
  var digest=await MD5.HashDataAsync(source,ct);source.Position=0;
  var upload=await Request(b.Endpoint,"getuploadurl",new{base_info=BaseInfo,filekey,media_type=3,to_user_id=b.Peer,
   rawsize=size,rawfilemd5=Convert.ToHexString(digest).ToLowerInvariant(),filesize=encryptedSize,no_need_thumb=true,aeskey=hex},b.Credential,ct);
  var url=Field(upload,"upload_full_url");
  if(url.Length==0)url=Cdn+"/upload?encrypted_query_param="+Uri.EscapeDataString(Field(upload,"upload_param"))+"&filekey="+filekey;
  using var encryptor=aes.CreateEncryptor();
  using var encrypted=new CryptoStream(source,encryptor,CryptoStreamMode.Read,leaveOpen:true);
  using var content=new StreamContent(encrypted);content.Headers.ContentLength=encryptedSize;content.Headers.ContentType=new("application/octet-stream");
  using var response=await http.PostAsync(Trusted(url,true),content,ct);response.EnsureSuccessStatusCode();
  if(!response.Headers.TryGetValues("x-encrypted-param",out var values)||values.FirstOrDefault() is not {Length:>0} reference)throw new HttpRequestException("微信文件上传尚未确认。");
  await authorize();
  await SendAsync(b,context,id.ToString("N"),new{type=4,file_item=new{file_name=filename,len=size.ToString(System.Globalization.CultureInfo.InvariantCulture),
   media=new{encrypt_query_param=reference,aes_key=Convert.ToBase64String(Encoding.ASCII.GetBytes(hex)),encrypt_type=1}}},ct);
 }
}
