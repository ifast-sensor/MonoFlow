using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal sealed partial class Workspace
{
    // Count and page execute in the same transaction with the same authorization predicate.
    private async Task<PageResult<T>> PageAsync<T>(string select, string from, string where, string order, object arguments, ListQuery query)
    {
        var args = new DynamicParameters(arguments);
        var total = await connection.ExecuteScalarAsync<long>($"SELECT count(*) {from} WHERE {where}", args, transaction);
        var page = (int)Math.Min(query.Page, Math.Max(1, (total + query.PageSize - 1) / query.PageSize));
        args.Add("take", query.PageSize); args.Add("skip", (long)(page - 1) * query.PageSize);
        var items = await Query<T>($"SELECT {select} {from} WHERE {where} ORDER BY {order} LIMIT @take OFFSET @skip", args);
        return new(items, total, page, query.PageSize);
    }
    public Task<PageResult<Customer>> CustomerPageAsync(Actor actor, CustomerQuery q)
    {
        var grants = actor.Grants.Where(g => g.Permission == "customer.view").ToArray();
        var where = $"""
            c.company_id=@CompanyId AND {CustomerAccessSql(actor,"c")}
            AND (@Status='all' OR c.active=(@Status='active')) AND (@Type='' OR c.customer_type=@Type)
            AND (@Relation='all' OR (@Relation='owner' AND c.owner_id=@Id) OR (@Relation='collaborator' AND EXISTS(SELECT 1 FROM customer_collaborators b WHERE b.company_id=c.company_id AND b.customer_id=c.id AND b.user_id=@Id)))
            """;
        where+=ReceiptFilter(q.CollectionStatus,ReceiptAccess(actor,q.ReceiptAudience,"rc"),true);
        var order = q.Sort switch { "code" => "c.code,c.id", "name" => "c.name,c.id", _ => "c.updated_at DESC,c.id" };
        return BusinessPageAsync<Customer>("c.*,u.name AS owner_name", "FROM customers c JOIN users u ON u.id=c.owner_id AND u.company_id=c.company_id", where, order,
            new { actor.CompanyId, actor.Id, all = grants.Any(g=>g.Scope==DataScope.All), own = grants.Any(g=>g.Scope is DataScope.Owner or DataScope.Business), business = grants.Any(g=>g.Scope==DataScope.Business), q.Search, pattern=Pattern(q.Search), q.Status, q.Type, q.Relation, receiptDate=BusinessDate.Today }, q,"customer","c","c.name ILIKE @pattern ESCAPE '!' OR c.code ILIKE @pattern ESCAPE '!' OR c.short_name ILIKE @pattern ESCAPE '!' OR c.tax_no ILIKE @pattern ESCAPE '!'","lower(c.code)=lower(@searchExact) OR lower(c.name)=lower(@searchExact) OR lower(c.short_name)=lower(@searchExact) OR lower(c.tax_no)=lower(@searchExact)",matchEvidence:true,exactOnly:q.ExactMatch);
    }
    public Task<PageResult<AliasSubmission>> AliasPageAsync(Guid company, AliasQuery q) => PageAsync<AliasSubmission>(
        "s.id,s.product_id,s.term,s.source,s.status,s.created_at,s.reason,s.version,u.name AS submitted_by,r.name AS reviewed_by",
        "FROM product_alias_submissions s JOIN users u ON u.id=s.submitted_by LEFT JOIN users r ON r.id=s.reviewed_by",
        "s.company_id=@company AND (@ProductId::uuid IS NULL OR s.product_id=@ProductId) AND (@Status='all' OR s.status=@Status) AND (@Search='' OR s.term ILIKE @pattern ESCAPE '!' OR s.source ILIKE @pattern ESCAPE '!')",
        "s.created_at DESC,s.id", new { company, q.ProductId, q.Status, q.Search, pattern=Pattern(q.Search) }, q);
    public Task<IReadOnlyList<PersonOption>> PeopleAsync(Guid company, Guid[] ids) => Query<PersonOption>("SELECT id,name,login,active FROM users WHERE company_id=@company AND id=ANY(@ids) ORDER BY name,id",new {company,ids});
    public Task<PageResult<PersonOption>> PeoplePageAsync(Guid company,ListQuery q) => PageAsync<PersonOption>("id,name,login,active", "FROM users", "company_id=@company AND active AND customer_id IS NULL AND (@Search='' OR name ILIKE @pattern ESCAPE '!' OR login ILIKE @pattern ESCAPE '!')", "name,id",new {company,q.Search,pattern=Pattern(q.Search)},q);
    public async Task SaveCollaborationAsync(Actor actor, Customer previous, CollaborationChange change)
    {
        Changed(await Execute("UPDATE customers SET owner_id=@OwnerId,updated_by=@Id,updated_at=now(),version=version+1 WHERE company_id=@CompanyId AND id=@CustomerId AND version=@Version",new {change.OwnerId,actor.Id,actor.CompanyId,change.CustomerId,change.Version}));
        await Execute("DELETE FROM customer_collaborators WHERE company_id=@CompanyId AND customer_id=@CustomerId",new {actor.CompanyId,change.CustomerId});
        foreach(var user in change.Collaborators) await Execute("INSERT INTO customer_collaborators(company_id,customer_id,user_id) VALUES(@CompanyId,@CustomerId,@user)",new {actor.CompanyId,change.CustomerId,user});
        var details=System.Text.Json.JsonSerializer.Serialize(new {before=new{owner=previous.OwnerId,collaborators=previous.BusinessUsers.Order().ToArray()},after=new{owner=change.OwnerId,collaborators=change.Collaborators.Order().ToArray()},reason=change.Reason});
        await Audit(actor,"customer.collaboration",change.CustomerId,details);
    }
}
