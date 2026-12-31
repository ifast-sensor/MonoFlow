using System.Text.RegularExpressions;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed class BaselineContractTests
{
    [Fact]
    public void Application_and_help_report_the_release_version()
    {
        foreach (var assembly in new[] {typeof(Database).Assembly, typeof(MonoFlow.Application.AgentHelpCatalog).Assembly, typeof(MonoFlow.Web.UiText).Assembly})
            Assert.Equal("1.0", System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)!.InformationalVersion);
        Assert.Equal("1.0", MonoFlow.Application.AgentHelpCatalog.Version);
    }

    [Fact]
    public void Startup_and_restore_require_current_migrations_and_reject_unknown_versions()
    {
        var current=typeof(Database).Assembly.GetManifestResourceNames().Where(n=>n.Contains(".Migrations.")&&n.EndsWith(".sql")).ToArray();
        DatabaseMigrator.ValidateAppliedMigrations(current);
        Assert.Throws<InvalidOperationException>(()=>DatabaseMigrator.ValidateAppliedMigrations(current.Append("MonoFlow.Infrastructure.Migrations.111_retire_embedding_deployments.sql")));
        Assert.Throws<InvalidOperationException>(()=>DatabaseMigrator.ValidateAppliedMigrations([]));
        foreach(var missing in current)Assert.Throws<InvalidOperationException>(()=>DatabaseMigrator.ValidateAppliedMigrations(current.Where(n=>n!=missing)));
        Assert.Throws<InvalidOperationException>(()=>DatabaseMigrator.ValidateAppliedMigrations(current.Append("MonoFlow.Infrastructure.Migrations.20261022_001_future.sql")));
        Assert.Throws<InvalidOperationException>(()=>DatabaseMigrator.ValidateAppliedMigrations(current.Append("unrecognized.sql")));
    }

    [Fact]
    public void Fresh_installation_uses_one_baseline_and_upgrade_scripts_are_isolated()
    {
        var resources=typeof(Database).Assembly.GetManifestResourceNames();
        Assert.Equal("MonoFlow.Infrastructure.Migrations.20261231_000_initial.sql",DatabaseMigrator.BaselineName);
        var migrations=resources.Where(n=>n.Contains(".Migrations.")).OrderBy(n=>n,StringComparer.Ordinal).ToArray();
        Assert.Equal(DatabaseMigrator.BaselineName, Assert.Single(migrations));
        var upgrade = DatabaseMigrator.UpgradeScripts().Select(s => s.Name).ToArray();
        Assert.Equal(67, upgrade.Length);
        Assert.EndsWith("20261230_003_settlement_evidence_files.sql", upgrade.Last());
        var previous = upgrade.Prepend(DatabaseMigrator.PreviousBaseline).ToArray();
        DatabaseMigrator.ValidateAppliedMigrations(previous);
        Assert.Throws<InvalidOperationException>(()=>DatabaseMigrator.ValidateAppliedMigrations(previous.SkipLast(1)));
        Assert.Throws<InvalidOperationException>(()=>DatabaseMigrator.ValidateAppliedMigrations(previous.Concat(migrations)));
        Assert.Throws<InvalidOperationException>(()=>DatabaseMigrator.ValidateAppliedMigrations(migrations.Concat(migrations)));
        Assert.All(migrations,name=>
            Assert.Matches(@"\.Migrations\.\d{8}_\d{3}_[^.]+\.sql$",name));
        Assert.DoesNotContain(typeof(BaselineContractTests).Assembly.GetManifestResourceNames(),n=>n.Contains(".Migrations."));
    }

    [Fact]
    public void Baseline_seeds_only_builtin_permissions_and_already_uses_external_file_storage()
    {
        using var reader=new StreamReader(typeof(Database).Assembly.GetManifestResourceStream(DatabaseMigrator.BaselineName)!);
        var sql=reader.ReadToEnd();
        var inserts=sql.Split('\n').Where(l=>l.StartsWith("INSERT INTO ")).ToArray();
        Assert.Equal("INSERT INTO public.agent_read_revision_base (revision) VALUES (0);", inserts.Last());
        inserts = inserts[..^1];
        Assert.Equal(PermissionCatalog.All.Count(), inserts.Length);
        Assert.Contains("SELECT public.ensure_agent_read_revision_triggers();", sql);
        Assert.Contains("CREATE TABLE public.contract_invoices (", sql);
        Assert.Contains("CREATE TABLE public.contract_receipts (", sql);
        Assert.Contains("invoices_verified boolean", sql);
        Assert.All(inserts,l=>Assert.StartsWith("INSERT INTO public.permissions ",l));
        var all=string.Join("\n",typeof(Database).Assembly.GetManifestResourceNames().Where(n=>n.Contains(".Migrations.")&&n.EndsWith(".sql"))
            .Select(n=>{using var r=new StreamReader(typeof(Database).Assembly.GetManifestResourceStream(n)!);return r.ReadToEnd();}));
        foreach(var permission in PermissionCatalog.All)
            Assert.Contains($"'{permission.Code}'",all);
        Assert.Contains("CREATE TABLE public.loans (",all);
        Assert.Contains("CREATE TABLE public.loan_items (",all);
        Assert.Contains("CREATE TABLE public.loan_returns (",all);
        Assert.Contains("'loan.view'",all);
        Assert.Contains("'loan.write'",all);
        Assert.Contains("'loan.return'",all);
        Assert.Contains("'loan.delete'",all);
        Assert.Contains("CREATE TABLE public.customer_activities (",sql);
        Assert.Contains("CREATE INDEX customer_activities_history ON public.customer_activities",sql);
        Assert.Contains("'customer_activity'::text",sql);
        // The final structure includes the original loan and quota additions.
        Assert.Contains("CREATE TABLE public.loan_returns (",sql);
        Assert.Contains("'loan.delete'",sql);
        Assert.Contains("daily_token_budget bigint DEFAULT 40000000 NOT NULL",sql);
        Assert.Contains("quota_reset_at timestamp with time zone",sql);
        Assert.Contains("usage_day date GENERATED ALWAYS AS ((timezone('Asia/Shanghai'::text, created_at))::date) STORED",sql);
        Assert.Contains("CREATE INDEX model_observations_user_usage ON public.model_observations",sql);
        Assert.Contains("ADD CONSTRAINT model_observations_company_id_user_id_fkey FOREIGN KEY (company_id, user_id) REFERENCES public.users(company_id, id)",sql);
        Assert.Contains("CREATE VIEW public.document_attachments_read",sql);
        Assert.Contains("CREATE VIEW public.knowledge_versions_read",sql);
        Assert.DoesNotContain("office_data bytea",sql);
        Assert.DoesNotContain("CREATE TABLE public.embedding_deployments",sql);
        Assert.DoesNotContain("\\restrict",sql);
        Assert.DoesNotContain("schemaversions",sql);
        var deferred=Regex.Matches(sql,@"^ALTER TABLE.*?;",RegexOptions.Multiline|RegexOptions.Singleline);
        Assert.All(deferred.Cast<Match>(),m=>Assert.Contains("ADD CONSTRAINT",m.Value));
        Assert.All(deferred.Cast<Match>(),m=>Assert.Contains("FOREIGN KEY",m.Value));
        Assert.Contains("'processing.resources'",sql);
        Assert.DoesNotContain("DROP CONSTRAINT",sql);
        Assert.DoesNotContain("ADD COLUMN",sql);
        Assert.DoesNotContain("DROP COLUMN",sql);
        Assert.DoesNotContain("shipment_return_line_key",sql);
    }
}
