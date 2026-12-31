using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public async Task<long> RemoveCustomerDetailAsync(Actor a, Guid customer, long version, Guid detail, bool address)
    {
        var args = new { a.CompanyId, by=a.Id, customer, version, detail };
        Changed(await Execute("UPDATE customers SET version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@customer AND version=@version",args));
        var table=address?"customer_addresses":"customer_contacts";
        var flags=address?"default_shipping=false,default_billing=false":"is_primary=false";
        Changed(await Execute($"UPDATE {table} SET {flags},active=false,removed_at=now(),removed_by=@by WHERE company_id=@CompanyId AND customer_id=@customer AND id=@detail AND removed_at IS NULL",args));
        await Audit(a,address?"customer.address.remove":"customer.contact.remove",customer,JsonSerializer.Serialize(new {detail,version=version+1}));
        return version+1;
    }
}
