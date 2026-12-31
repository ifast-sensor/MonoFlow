using Dapper;
using MonoFlow.Infrastructure;
using Npgsql;

namespace MonoFlow.Tests;

// Migration dominates the cost of every database test. Build it once per test process, then let each test
// clone an isolated database from the template; migration-specific tests keep creating empty databases.
internal static class TestDatabaseTemplate
{
    static readonly SemaphoreSlim Gate = new(1, 1);
    static readonly object OwnedLock = new();
    static readonly List<string> Owned = [];
    static readonly HashSet<string> AgentClones = new(StringComparer.Ordinal);
    static string? adminConnectionString;
    static string? migrated;
    static string? agent;
    static bool exitHookRegistered;

    internal static Task<string> CreateEmptyAsync(NpgsqlConnection admin) => CreateAsync(admin, null);

    internal static async Task<string> CloneMigratedAsync(NpgsqlConnection admin) =>
        await CreateAsync(admin, await EnsureMigratedAsync(admin));

    internal static async Task<string?> CloneAgentAsync(NpgsqlConnection admin)
    {
        if (agent is null) return null;
        var connection = await CreateAsync(admin, agent);
        lock (OwnedLock) AgentClones.Add(connection);
        return connection;
    }

    internal static bool IsAgentClone(string connectionString)
    {
        lock (OwnedLock) return AgentClones.Contains(connectionString);
    }

    internal static async Task DropAsync(NpgsqlConnection admin, string connectionString)
    {
        lock (OwnedLock) AgentClones.Remove(connectionString);
        if (TestDatabaseRetention.Enabled) return;
        await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {DatabaseName(connectionString)} WITH (FORCE)");
    }

    internal static async Task PublishAgentAsync(string connectionString)
    {
        await Gate.WaitAsync();
        try
        {
            if (agent is not null) return;
            // A historical upgrade fixture must not become the template for new installations.
            await using (var source = new NpgsqlConnection(connectionString))
                if (!await source.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM schemaversions WHERE scriptname=@name)",
                    new { name = DatabaseMigrator.BaselineName })) return;
            await using var admin = await OpenAdminAsync();
            var target = DatabaseName(connectionString);
            var created = NewName("monoflow_test_agent_");
            await admin.ExecuteAsync($"ALTER DATABASE {target} RENAME TO {created}");
            try { await admin.ExecuteAsync($"CREATE DATABASE {target} TEMPLATE {created}"); }
            catch
            {
                await admin.ExecuteAsync($"ALTER DATABASE {created} RENAME TO {target}");
                throw;
            }
            agent = created;
            Track(created);
            lock (OwnedLock) AgentClones.Add(connectionString);
        }
        finally { Gate.Release(); }
    }

    static async Task<string> EnsureMigratedAsync(NpgsqlConnection admin)
    {
        if (migrated is not null) return migrated;
        await Gate.WaitAsync();
        try
        {
            if (migrated is not null) return migrated;
            adminConnectionString ??= admin.ConnectionString;
            RegisterExitHook();
            var name = NewName("monoflow_test_base_");
            await admin.ExecuteAsync($"CREATE DATABASE {name}");
            try
            {
                await using var db = new Database(AdminConnectionString(name));
                await db.MigrateAsync();
            }
            catch
            {
                await admin.ExecuteAsync($"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
                throw;
            }
            migrated = name;
            Track(name);
            return name;
        }
        finally { Gate.Release(); }
    }

    static async Task<string> CreateAsync(NpgsqlConnection admin,string? template)
    {
        var name = NewName("monoflow_test_");
        await admin.ExecuteAsync($"CREATE DATABASE {name}" + (template is null ? "" : $" TEMPLATE {template}"));
        return new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = name, Pooling = false }.ConnectionString;
    }

    static string DatabaseName(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString).Database!;
    static string NewName(string prefix) => prefix + Guid.NewGuid().ToString("N");
    static string AdminConnectionString(string database) =>
        new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = database, Pooling = false }.ConnectionString;

    static async Task<NpgsqlConnection> OpenAdminAsync()
    {
        adminConnectionString ??= Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN") ??
            throw new InvalidOperationException("MONOFLOW_TEST_ADMIN is required for PostgreSQL tests.");
        RegisterExitHook();
        var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    static void Track(string name) { lock (OwnedLock) Owned.Add(name); }

    static void RegisterExitHook()
    {
        lock (OwnedLock)
        {
            if (exitHookRegistered) return;
            exitHookRegistered = true;
            AppDomain.CurrentDomain.ProcessExit += static (_, _) => DropOwned();
        }
    }

    static void DropOwned()
    {
        string[] names;
        lock (OwnedLock) names = Owned.ToArray();
        if (names.Length == 0 || adminConnectionString is null) return;
        try
        {
            using var admin = new NpgsqlConnection(adminConnectionString);
            admin.Open();
            foreach (var name in names)
            {
                try { admin.Execute($"DROP DATABASE IF EXISTS {name} WITH (FORCE)"); }
                catch { /* A crashed run may already have removed it. */ }
            }
        }
        catch { /* Process shutdown must never turn a successful test run into a failure. */ }
    }
}