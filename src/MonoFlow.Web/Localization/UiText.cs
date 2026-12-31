using System.Globalization;
using System.Resources;
using Microsoft.JSInterop;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;
public sealed class LanguageNotifications
{
 public event Action<Guid,Guid>? Changed;
 public void Publish(Guid company,Guid user)=>Changed?.Invoke(company,user);
}
// Explicit resource culture is circuit-local. Never change process culture or translate business values.
public sealed class UiText(InterfaceLanguageService preferences,SystemDisplaySettingsService display,LanguageNotifications notifications,IJSRuntime js,ILogger<UiText> logger):IDisposable
{
 static readonly ResourceManager Resources=new("MonoFlow.Web.Resources.Interface",typeof(UiText).Assembly);
 InterfaceLanguagePreference? saved; bool disposed,initialized;
 public SystemDisplaySettings Display {get;private set;}=new(new(),new(),new());
 public string Brand=>Display.Branding.Revision==0&&Language=="en-US"?"MonoFlow":Display.Branding.Name;
 public string Subtitle=>Display.Branding.Revision==0?this[Display.Branding.Subtitle]:Display.Branding.Subtitle;
 public string Footer=>Display.Branding.Revision==0?this[Display.Branding.Copyright].Replace("{Year}",BusinessDate.Today.Year.ToString(CultureInfo.InvariantCulture)):Display.Branding.Footer;
 public string Language {get;private set;}="zh-CN";
 public string? LanguageOverride=>saved?.LanguageOverride;
 public string? Error {get;private set;}
 public bool Busy {get;private set;}
 public event Action? Changed;
 public string this[string? text]
 {
  get{if(string.IsNullOrEmpty(text))return "";if(text=="易单")return Brand;
   var value=Translate(text,Language);
   if(text.Contains("| 易单"))value=Language=="zh-CN"?value.Replace("| 易单","| "+Brand):value.Replace("| MonoFlow","| "+Brand);
   return value;}
 }
 internal static string Translate(string text,string language)=>Resources.GetString(text,CultureInfo.GetCultureInfo(language))??text;
 public string State(string state)=>this[state switch{"running"=>"正在处理","ready"=>"已就绪","failed"=>"未完成","staged"=>"待发布","active"=>"已启用","retained"=>"保留回滚","estimated"=>"已估算","completed"=>"已完成","verified"=>"已验证",_=>"未知"}];
 public string Price(decimal? value)=>value is null?"—":BusinessNumberFormatter.Price(value.Value,Display.Numbers);
 public string Parameter(decimal value)=>BusinessNumberFormatter.Parameter(value,Display.Numbers);
 public string Format(string text,params object?[] values)=>string.Format(CultureInfo.InvariantCulture,this[text],values);
 public async Task InitializeAsync(bool authenticated)
 {
  if(authenticated){Display=await display.GetAsync();saved=await preferences.GetAsync();Language=saved.EffectiveLanguage;notifications.Changed-=OnNotification;notifications.Changed+=OnNotification;}
  else{Display=await display.PublicAsync();var value=await js.InvokeAsync<string?>("monoLanguage.readGuest");Language=value is "zh-CN" or "en-US"?value:Display.Language.Language;}
  initialized=true;Changed?.Invoke();await RenderLanguage();
 }
 public async Task ChooseAsync(string? language)
 {
  if(Busy||disposed||!initialized)return;if(language is not null and not "zh-CN" and not "en-US")return;
  Busy=true;Error=null;Changed?.Invoke();
  try{
   if(saved is null){Language=language??"zh-CN";await js.InvokeVoidAsync("monoLanguage.saveGuest",Language);}
   else{saved=await preferences.SaveAsync(language,saved.Revision);Language=saved.EffectiveLanguage;notifications.Publish(saved.CompanyId,saved.UserId);}
   await RenderLanguage();
  }catch(RuleViolation ex){Error=ex.Message;}catch(JSDisconnectedException){}catch(Exception ex){logger.LogWarning(ex,"Could not save interface language");Error="语言设置暂时无法保存，请稍后重试。";}finally{Busy=false;Changed?.Invoke();}
 }
 void OnNotification(Guid company,Guid user){if(!disposed&&saved?.CompanyId==company&&(saved.UserId==user||user==Guid.Empty))_=RefreshAsync();}
 async Task RefreshAsync(){try{var current=await preferences.GetAsync();Display=await display.GetAsync();if(disposed)return;if(saved is null||current.Revision>=saved.Revision){saved=current;Language=current.EffectiveLanguage;Changed?.Invoke();await RenderLanguage();}}catch(RuleViolation ex){if(!disposed){Error=ex.Message;Changed?.Invoke();}}catch(ObjectDisposedException){}catch(JSDisconnectedException){}catch(Exception ex){logger.LogWarning(ex,"Could not refresh interface language");if(!disposed){Error="语言设置暂时无法同步，请稍后重试。";Changed?.Invoke();}} }
 async Task RenderLanguage(){try{await js.InvokeVoidAsync("monoLanguage.setDocument",Language);}catch(JSDisconnectedException){} }
 public void Dispose(){disposed=true;notifications.Changed-=OnNotification;}
}
