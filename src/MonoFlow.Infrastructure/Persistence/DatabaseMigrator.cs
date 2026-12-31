using Dapper;
using DbUp;
using DbUp.Engine;
using Npgsql;

namespace MonoFlow.Infrastructure;

internal static class DatabaseMigrator
{
    const string CurrentPrefix = "MonoFlow.Infrastructure.Migrations.";
    const string UpgradePrefix = "MonoFlow.Infrastructure.UpgradeTo10.";
    internal const string BaselineName = CurrentPrefix + "20261231_000_initial.sql";
    internal const string PreviousBaseline = CurrentPrefix + "20261022_000_initial.sql";

    // Fresh installs use one snapshot. Existing installations keep their original DbUp history.
    // Both receive the same post-1.0 scripts, under the same journal names.
    static readonly string[] Resources = typeof(Database).Assembly.GetManifestResourceNames();
    static readonly Dictionary<string,string> Current = Resources
        .Where(n => n.StartsWith(CurrentPrefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
        .ToDictionary(n => n, StringComparer.Ordinal);
    static readonly Dictionary<string,string> Upgrade = Resources
        .Where(n => n.StartsWith(UpgradePrefix, StringComparison.Ordinal))
        .ToDictionary(n => CurrentPrefix + n[UpgradePrefix.Length..], n => n, StringComparer.Ordinal);

    internal static IEnumerable<SqlScript> UpgradeScripts() => ReadScripts(Upgrade);
    static IEnumerable<SqlScript> ReadScripts(IEnumerable<KeyValuePair<string,string>> resources)
    {
        foreach (var (name, resource) in resources.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            using var reader = new StreamReader(typeof(Database).Assembly.GetManifestResourceStream(resource)!);
            yield return new SqlScript(name, reader.ReadToEnd());
        }
    }

    static bool ValidateHistory(IReadOnlyCollection<string> history, bool requireComplete)
    {
        var previous = history.Contains(PreviousBaseline);
        var applied = history.ToHashSet(StringComparer.Ordinal);
        var expected = Current.Keys.ToHashSet(StringComparer.Ordinal);
        if (previous)
        {
            expected.Remove(BaselineName);
            expected.Add(PreviousBaseline);
            expected.UnionWith(Upgrade.Keys);
        }
        if (applied.Count != history.Count || !applied.IsSubsetOf(expected))
            throw new InvalidOperationException("数据库包含当前程序不认识的迁移或重复记录，不能用此版本启动、升级或恢复。");
        if (requireComplete && !expected.SetEquals(applied))
            throw new InvalidOperationException("数据库缺少当前版本所需的初始化基线或迁移，请先核对恢复版本并执行部署迁移。");
        return previous;
    }

    internal static void ValidateAppliedMigrations(IEnumerable<string> history) =>
        ValidateHistory(history.ToArray(), requireComplete: true);

    internal static async Task UpgradeAsync(string connectionString, IReadOnlyList<SqlScript>? scripts = null)
    {
        // A dedicated, non-pooled session keeps the locks across DbUp's connections
        // and coordinates migrations with application writes and consistent backups.
        await using var guard = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await guard.OpenAsync();
        await guard.ExecuteAsync($"SELECT pg_advisory_lock({DatabaseLocks.Upgrade}); SELECT pg_advisory_lock({DatabaseLocks.Files}); SELECT pg_advisory_lock(723628150);", commandTimeout: 300);
        scripts ??= await PendingScriptsAsync(guard);

        var builder = DeployChanges.To.PostgresqlDatabase(connectionString, "public")
            .JournalToPostgresqlTable("public", "schemaversions")
            .WithTransaction().WithExecutionTimeout(TimeSpan.FromMinutes(5)).WithVariablesDisabled();
        builder.WithScripts(scripts);
        var result = builder.Build().PerformUpgrade();
        if (!result.Successful) throw new InvalidOperationException("数据库升级失败：" + result.ErrorScript?.Name, result.Error);
        await using var transaction = await guard.BeginTransactionAsync();
        if(await guard.ExecuteScalarAsync<bool>("SELECT to_regprocedure('public.ensure_agent_read_revision_triggers()') IS NOT NULL",transaction:transaction))
            await guard.ExecuteAsync(new CommandDefinition("SELECT public.ensure_agent_read_revision_triggers()",transaction:transaction,commandTimeout:300));
        await transaction.CommitAsync();
    }

    static async Task<IReadOnlyList<SqlScript>> PendingScriptsAsync(NpgsqlConnection guard)
    {
        var journal = await guard.ExecuteScalarAsync<bool>("SELECT to_regclass('public.schemaversions') IS NOT NULL");
        string[] applied = journal ? (await guard.QueryAsync<string>("SELECT scriptname FROM public.schemaversions")).ToArray() : [];
        if (!applied.Contains(BaselineName) && !applied.Contains(PreviousBaseline) &&
            (applied.Length > 0 || await guard.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM pg_tables WHERE schemaname='public' AND tablename<>'schemaversions')")))
            throw new InvalidOperationException($"数据库缺少当前初始化基线 {BaselineName.Split('.')[^2]}。仅支持空库或已有受支持基线的数据库，请核对原数据库及升级记录。");

        var previous = ValidateHistory(applied, requireComplete: false);
        var resources = previous ? Upgrade.Concat(Current.Where(pair => pair.Key != BaselineName)) : Current;
        return ReadScripts(resources.Where(pair => !applied.Contains(pair.Key))).ToArray();
    }
}
