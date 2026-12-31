using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
    static async Task<AgentAvailability> Availability(IWorkspace db, Actor actor)
    {
        RequireSession(actor);
        var version = await db.ActiveModelVersionAsync(actor.CompanyId);
        // Only booleans leave the application layer; never expose connection settings or credentials.
        var connection = version is null ? null : await db.ModelConnectionAsync(actor.CompanyId, version.Value);
        return new(connection is not null, connection?.Tools == true, actor.Has("system.model")){StateActionsEnabled=(await db.AgentPolicyAsync(actor.CompanyId)).EnableStateActions};
    }
    public Task<AgentAvailability> AvailabilityAsync() => run.AgentRead(Availability);
    public Task<AgentHelpView> HelpAsync(string? topic = null) => run.AgentRead(async (db, actor) =>
    {
        RequireSession(actor);
        return new AgentHelpView(AgentHelpCatalog.Version, AgentHelpCatalog.For([actor], topic), await Availability(db, actor));
    });
}
