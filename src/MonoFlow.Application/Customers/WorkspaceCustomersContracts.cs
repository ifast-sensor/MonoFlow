using MonoFlow.Domain;
namespace MonoFlow.Application;

public partial interface IWorkspace
{
    Task<Customer?> CustomerAsync(Guid company, Guid id);
    Task SaveCustomerAsync(Actor actor, Customer customer);
}
