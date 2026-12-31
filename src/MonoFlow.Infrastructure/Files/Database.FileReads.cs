using MonoFlow.Application;
namespace MonoFlow.Infrastructure;

public sealed record OpenedFile<T>(T Metadata,Stream Content);
public sealed partial class Database
{
 // Authorize and open the immutable file in one protected transaction. Streaming uses the
 // already-open handle after commit: no database connection or global lock is held for a download.
 public async Task<OpenedFile<T>> OpenFileAsync<T>(Func<IUnitOfWork,Task<T>> authorize,Func<T,Guid> fileId,CancellationToken token=default)
 {
  Stream? stream=null;
  try
  {
   return await TransactionAsync(async workspace=>
   {
    token.ThrowIfCancellationRequested();
    // Some downloads record an access audit. Reuse that service inside this transaction.
    var metadata=await authorize(new FileUnitOfWork(workspace));
    stream=await Files.OpenReadAsync(fileId(metadata),token);
    return new OpenedFile<T>(metadata,stream);
   },System.Data.IsolationLevel.ReadCommitted,readOnly:false);
  }
  catch{if(stream is not null)await stream.DisposeAsync();throw;}
 }
 sealed class FileUnitOfWork(IWorkspace workspace):IUnitOfWork
 {
  public Task<T> QueryAsync<T>(Func<IWorkspace,Task<T>> action)=>action(workspace);
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>action(workspace);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>action(workspace);
 }
}
