namespace MonoFlow.Application;
public sealed record StoredFileContent(Guid Id,long Size,string Sha256);
public interface IFileStorage
{
 Task<StoredFileContent> WriteAsync(Stream source,CancellationToken token=default);
 Task<Stream> OpenReadAsync(Guid id,CancellationToken token=default);
 Task DeleteAsync(Guid id,CancellationToken token=default);
}
