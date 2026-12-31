namespace MonoFlow.Application;

public sealed record DocumentPageImage(int Page,int TotalPages,int Width,int Height,byte[] Data)
{
 public string Kind{get;init;}="page";
 public string Location{get;init;}="";
 public string MediaType{get;init;}="image/png";
}
public interface IDocumentPageRenderer
{
 Task<DocumentPageImage> RenderAsync(string name,byte[] data,int page,CancellationToken token);
}
// Vision reads normalize pixels inside the isolated worker so the returned payload stays bounded.
public interface IDocumentPageVisionRenderer
{
 Task<DocumentPageImage> RenderForVisionAsync(string name,byte[] data,int page,CancellationToken token);
}
