using Microsoft.AspNetCore.Components;
namespace MonoFlow.Web;
// Rerender existing component instances without changing parameters or reloading their edit models.
public abstract class LocalizedComponentBase:ComponentBase,IDisposable
{
 // A component can own several routes with otherwise identical parameters.
 [Parameter] public string WorkspaceRoute {get;set;}="";
 [Inject] protected UiText Locale {get;set;}=null!;
 bool disposed;
 protected override void OnInitialized(){Locale.Changed+=LanguageChanged;base.OnInitialized();}
 void LanguageChanged(){if(!disposed)_=InvokeAsync(StateHasChanged);}
 public virtual void Dispose(){disposed=true;Locale.Changed-=LanguageChanged;}
}
