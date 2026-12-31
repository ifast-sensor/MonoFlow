using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    // Apply every audience member's customer scope before count and pagination.
    static string CustomerActivityAccess(IReadOnlyList<Actor> audience, DynamicParameters args)
    {
        var clauses = new List<string>();
        for (var i = 0; i < audience.Count; i++)
        {
            var actor = audience[i];
            if (actor.IsCustomer || actor.CompanyId != audience[0].CompanyId) return "false";
            var key = "viewer" + i; args.Add(key, actor.Id);
            clauses.Add(CustomerAccessSql(actor,"c").Replace("@Id","@" + key));
        }
        return audience.Count == 0 ? "false" : string.Join(" AND ", clauses);
    }
    const string ActivitySelect = "a.*,c.code customer_code,c.name customer_name,u.name author";
    const string ActivityFrom = "FROM customer_activities a JOIN customers c ON c.company_id=a.company_id AND c.id=a.customer_id JOIN users u ON u.company_id=a.company_id AND u.id=a.created_by";
    public Task<CustomerActivity?> CustomerActivityAsync(Guid company, Guid id) => One<CustomerActivity>("SELECT " + ActivitySelect + " " + ActivityFrom + " WHERE a.company_id=@company AND a.id=@id", new { company, id });
    public Task<PageResult<CustomerActivity>> CustomerActivityPageAsync(IReadOnlyList<Actor> audience, CustomerActivityQuery q)
    {
        var args = new DynamicParameters(new { CompanyId = audience[0].CompanyId, q.CustomerId, q.From, q.Through, q.Search, pattern = Pattern(q.Search) });
        var allowed = CustomerActivityAccess(audience, args);
        return BusinessPageAsync<CustomerActivity>(ActivitySelect, ActivityFrom,
            "a.company_id=@CompanyId AND " + allowed + " AND (@CustomerId::uuid IS NULL OR a.customer_id=@CustomerId) AND (@From::date IS NULL OR a.occurred_on>=@From) AND (@Through::date IS NULL OR a.occurred_on<=@Through)",
            "a.occurred_on DESC,a.created_at DESC,a.id", args, q, "customer_activity", "a",
            "a.title ILIKE @pattern ESCAPE '!' OR a.body ILIKE @pattern ESCAPE '!' OR a.next_step ILIKE @pattern ESCAPE '!' OR a.contact_name ILIKE @pattern ESCAPE '!' OR c.name ILIKE @pattern ESCAPE '!' OR c.code ILIKE @pattern ESCAPE '!'",
            "lower(a.title)=lower(@searchExact)", accessAlias: "c");
    }
    public Task<PageResult<CustomerFollowUp>> CustomerFollowUpPageAsync(IReadOnlyList<Actor> audience, CustomerFollowUpQuery q)
    {
        var args = new DynamicParameters(new { CompanyId = audience[0].CompanyId, q.LastContactBefore, q.FollowUpThrough, q.Search, pattern = Pattern(q.Search) });
        var allowed = CustomerActivityAccess(audience, args);
        // Only the latest actual communication is considered; an older promise is not an open task.
        return PageAsync<CustomerFollowUp>("c.id customer_id,c.code customer_code,c.name customer_name,a.id activity_id,a.occurred_on last_contact_on,coalesce(a.title,'') title,coalesce(a.next_step,'') next_step,a.follow_up_on",
            "FROM customers c LEFT JOIN LATERAL (SELECT * FROM customer_activities x WHERE x.company_id=c.company_id AND x.customer_id=c.id ORDER BY x.occurred_on DESC,x.created_at DESC,x.id LIMIT 1) a ON true",
            "c.company_id=@CompanyId AND c.active AND " + allowed + " AND (@Search='' OR c.name ILIKE @pattern ESCAPE '!' OR c.code ILIKE @pattern ESCAPE '!') AND ((@LastContactBefore::date IS NULL AND @FollowUpThrough::date IS NULL) OR (@LastContactBefore::date IS NOT NULL AND (a.occurred_on IS NULL OR a.occurred_on<@LastContactBefore)) OR (@FollowUpThrough::date IS NOT NULL AND a.follow_up_on<=@FollowUpThrough))",
            "a.occurred_on NULLS FIRST,c.id", args, q);
    }
    public async Task SaveCustomerActivityAsync(Actor actor, CustomerActivityDraft d)
    {
        var args = new { actor.CompanyId, by = actor.Id, d.Id, d.CustomerId, d.Version, d.OccurredOn, d.Channel, d.ContactName, d.Title, d.Body, d.NextStep, d.FollowUpOn };
        if (d.Version == 0)
            await Execute("INSERT INTO customer_activities(id,company_id,customer_id,occurred_on,channel,contact_name,title,body,next_step,follow_up_on,created_by,updated_by) VALUES(@Id,@CompanyId,@CustomerId,@OccurredOn,@Channel,@ContactName,@Title,@Body,@NextStep,@FollowUpOn,@by,@by)", args);
        else Changed(await Execute("UPDATE customer_activities SET occurred_on=@OccurredOn,channel=@Channel,contact_name=@ContactName,title=@Title,body=@Body,next_step=@NextStep,follow_up_on=@FollowUpOn,updated_by=@by,updated_at=now(),version=version+1 WHERE company_id=@CompanyId AND id=@Id AND customer_id=@CustomerId AND created_by=@by AND version=@Version", args));
        await Audit(actor, "customer.activity." + (d.Version == 0 ? "create" : "update"), d.Id, System.Text.Json.JsonSerializer.Serialize(new { d.CustomerId, version = d.Version + 1 }));
    }
}
