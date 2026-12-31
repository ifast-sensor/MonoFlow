namespace MonoFlow.Application;

public interface IUnitOfWork
{
 // Database-only queries. The database implementation enforces a read-only transaction.
 Task<T> QueryAsync<T>(Func<IWorkspace,Task<T>> action)=>RunAsync(action);
 // Existing transactions may modify metadata or read file contents; retain their protection.
 Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action);
 Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action);
}
