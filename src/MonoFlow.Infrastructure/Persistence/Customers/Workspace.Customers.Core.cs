using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    public async Task<Customer?> CustomerAsync(Guid company, Guid id)
    {
        var item = await One<Customer>("SELECT * FROM customers WHERE company_id=@company AND id=@id", new { company, id });
        if (item is null) return null;
        item.Contacts = (await Query<Contact>("SELECT id,name,job_title,phone,email,is_primary AS primary,active FROM customer_contacts WHERE customer_id=@id AND company_id=@company AND removed_at IS NULL ORDER BY is_primary DESC,id", new { company, id })).ToList();
        item.Addresses = (await Query<Address>("SELECT * FROM customer_addresses WHERE customer_id=@id AND company_id=@company AND removed_at IS NULL ORDER BY default_shipping DESC,id", new { company, id })).ToList();
        item.BusinessUsers = (await Query<Guid>("SELECT user_id FROM customer_collaborators WHERE customer_id=@id AND company_id=@company", new { company, id })).ToHashSet();
        return item;
    }
    public async Task SaveCustomerAsync(Actor actor, Customer c)
    {
        if (c.Version == 0)
            await Execute("INSERT INTO customers(id,company_id,owner_id,code,name,short_name,customer_type,tax_no,payment_terms,account_name,bank_name,bank_account,bank_code,active,created_by,updated_by) VALUES(@Id,@CompanyId,@OwnerId,@Code,@Name,@ShortName,@CustomerType,@TaxNo,@PaymentTerms,@AccountName,@BankName,@BankAccount,@BankCode,@Active,@by,@by)", CustomerArgs(c, actor.Id));
        else Changed(await Execute("UPDATE customers SET code=@Code,name=@Name,short_name=@ShortName,customer_type=@CustomerType,tax_no=@TaxNo,payment_terms=@PaymentTerms,account_name=@AccountName,bank_name=@BankName,bank_account=@BankAccount,bank_code=@BankCode,active=@Active,updated_by=@by,updated_at=now(),version=version+1 WHERE id=@Id AND company_id=@CompanyId AND version=@Version", CustomerArgs(c, actor.Id)));
        // Omitted children are removed from the current directory, not erased from history.
        var contactIds = c.Contacts.Select(x => x.Id).ToArray(); var addressIds = c.Addresses.Select(x => x.Id).ToArray();
        var childArgs = new { c.Id, c.CompanyId, contactIds, addressIds, by = actor.Id };
        var removedContacts = await Query<Guid>("UPDATE customer_contacts SET is_primary=false,active=false,removed_at=now(),removed_by=@by WHERE customer_id=@Id AND company_id=@CompanyId AND removed_at IS NULL AND NOT(id=ANY(@contactIds)) RETURNING id", childArgs);
        var removedAddresses = await Query<Guid>("UPDATE customer_addresses SET default_shipping=false,default_billing=false,active=false,removed_at=now(),removed_by=@by WHERE customer_id=@Id AND company_id=@CompanyId AND removed_at IS NULL AND NOT(id=ANY(@addressIds)) RETURNING id", childArgs);
        await Execute("UPDATE customer_contacts SET is_primary=false WHERE customer_id=@Id AND company_id=@CompanyId AND removed_at IS NULL; UPDATE customer_addresses SET default_shipping=false,default_billing=false WHERE customer_id=@Id AND company_id=@CompanyId AND removed_at IS NULL", childArgs);
        foreach (var x in c.Contacts)
            Changed(await Execute("INSERT INTO customer_contacts(id,company_id,customer_id,name,job_title,phone,email,is_primary,active) VALUES(@Id,@company,@customer,@Name,@JobTitle,@Phone,@Email,@Primary,@Active) ON CONFLICT(id) DO UPDATE SET name=excluded.name,job_title=excluded.job_title,phone=excluded.phone,email=excluded.email,is_primary=excluded.is_primary,active=excluded.active WHERE customer_contacts.customer_id=@customer AND customer_contacts.company_id=@company AND customer_contacts.removed_at IS NULL", new { x.Id, company = c.CompanyId, customer = c.Id, x.Name, x.JobTitle, x.Phone, x.Email, x.Primary, x.Active }));
        foreach (var x in c.Addresses)
            Changed(await Execute("INSERT INTO customer_addresses(id,company_id,customer_id,label,line,country,province,city,district,postal_code,recipient,phone,default_shipping,default_billing,active) VALUES(@Id,@company,@customer,@Label,@Line,@Country,@Province,@City,@District,@PostalCode,@Recipient,@Phone,@DefaultShipping,@DefaultBilling,@Active) ON CONFLICT(id) DO UPDATE SET label=excluded.label,line=excluded.line,country=excluded.country,province=excluded.province,city=excluded.city,district=excluded.district,postal_code=excluded.postal_code,recipient=excluded.recipient,phone=excluded.phone,default_shipping=excluded.default_shipping,default_billing=excluded.default_billing,active=excluded.active WHERE customer_addresses.customer_id=@customer AND customer_addresses.company_id=@company AND customer_addresses.removed_at IS NULL", new { x.Id, company = c.CompanyId, customer = c.Id, x.Label, x.Line, x.Country,x.Province,x.City,x.District,x.PostalCode,x.Recipient, x.Phone, x.DefaultShipping, x.DefaultBilling, x.Active }));
        await Audit(actor, c.Version == 0 ? "customer.create" : "customer.update", c.Id, System.Text.Json.JsonSerializer.Serialize(new { c.Code, version = c.Version + 1, c.Active, removedContacts, removedAddresses }));
    }
    private static object CustomerArgs(Customer c, Guid by) => new { c.Id, c.CompanyId, c.OwnerId, c.Code, c.Name, c.ShortName, c.CustomerType, c.TaxNo, c.PaymentTerms, c.AccountName, c.BankName, c.BankAccount, c.BankCode, c.Active, c.Version, by };
}
