using Dapper;
using DbUp.Engine;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed class DbUpMigrationTests
{
    [PostgreSqlFact]
    public Task Agent_read_revision_triggers_cover_all_public_tables()=>InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        await sql.ExecuteAsync("CREATE TABLE public.agent_read_revision_probe(id integer)");await db.MigrateAsync();
        var missing=await sql.QueryAsync<string>("""
            SELECT n.nspname||'.'||c.relname FROM pg_class c
            JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname='public' AND c.relkind='r' AND c.relname NOT IN ('agent_read_revision_base','agent_read_revision_changes')
              AND (NOT EXISTS(SELECT 1 FROM pg_trigger t WHERE t.tgrelid=c.oid AND t.tgname='agent_read_revision_changed' AND NOT t.tgdeferrable AND NOT t.tgisinternal)
                OR NOT EXISTS(SELECT 1 FROM pg_trigger t WHERE t.tgrelid=c.oid AND t.tgname='agent_read_revision_truncated' AND NOT t.tgisinternal))
            """);
        Assert.Empty(missing);
        Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM pg_trigger WHERE tgrelid IN ('public.agent_read_revision_base'::regclass,'public.agent_read_revision_changes'::regclass) AND NOT tgisinternal"));
        var before=await sql.ExecuteScalarAsync<string>("SELECT public.agent_read_revision()");
        await sql.ExecuteAsync("INSERT INTO public.agent_read_revision_probe VALUES(1)");
        var inserted=await sql.ExecuteScalarAsync<string>("SELECT public.agent_read_revision()");Assert.NotEqual(before,inserted);
        await sql.ExecuteAsync("UPDATE public.agent_read_revision_probe SET id=2 WHERE id=1");
        var updated=await sql.ExecuteScalarAsync<string>("SELECT public.agent_read_revision()");Assert.NotEqual(inserted,updated);
        await sql.ExecuteAsync("DELETE FROM public.agent_read_revision_probe WHERE id=2");
        var deleted=await sql.ExecuteScalarAsync<string>("SELECT public.agent_read_revision()");Assert.NotEqual(updated,deleted);
        await sql.ExecuteAsync("INSERT INTO public.agent_read_revision_probe VALUES(3),(4),(5)");
        var bulk=await sql.ExecuteScalarAsync<string>("SELECT public.agent_read_revision()");Assert.Equal(1,long.Parse(bulk!)-long.Parse(deleted!));
        await sql.ExecuteAsync("TRUNCATE public.agent_read_revision_probe");
        var truncated=await sql.ExecuteScalarAsync<string>("SELECT public.agent_read_revision()");Assert.NotEqual(bulk,truncated);
        await using(var rollback=await sql.BeginTransactionAsync()){
            await sql.ExecuteAsync("INSERT INTO public.agent_read_revision_probe VALUES(6)",transaction:rollback);
            await rollback.RollbackAsync();
        }
        Assert.Equal(truncated,await sql.ExecuteScalarAsync<string>("SELECT public.agent_read_revision()"));
        await db.MigrateAsync();
    });
    [PostgreSqlFact]
    public Task Login_session_upgrade_preserves_user_versions_and_existing_data() => InEmptyDatabase(async cs =>
    {
        await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
        await using var db=new Database(cs);await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        await sql.ExecuteAsync("UPDATE users SET version=7,name='Existing account'");await db.MigrateAsync();await db.MigrateAsync();
        Assert.Equal(7,await sql.ExecuteScalarAsync<long>("SELECT security_version FROM users"));Assert.Equal(7,await sql.ExecuteScalarAsync<long>("SELECT version FROM users"));
        Assert.Equal("Existing account",await sql.ExecuteScalarAsync<string>("SELECT name FROM users"));Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM login_sessions"));
    });
    [PostgreSqlFact]
    public Task Group_confirmation_upgrade_defaults_existing_members_to_manual_and_is_repeatable() => InEmptyDatabase(async cs =>
    {
        await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
        await using var db=new Database(cs);await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        await sql.ExecuteAsync("""
          ALTER TABLE conversation_members DROP COLUMN confirmation_mode;
          INSERT INTO agent_conversations(id,company_id,owner_id,title,security_stamp,kind) SELECT gen_random_uuid(),company_id,id,'Existing group','','group' FROM users WHERE login='admin';
          INSERT INTO conversation_members(company_id,conversation_id,user_id,joined_after,active) SELECT company_id,id,owner_id,0,true FROM agent_conversations;
          """);
        await db.MigrateAsync();await db.MigrateAsync();
        Assert.Equal("manual",await sql.ExecuteScalarAsync<string>("SELECT confirmation_mode FROM conversation_members"));
        await sql.ExecuteAsync("UPDATE conversation_members SET confirmation_mode='automatic'");await db.MigrateAsync();
        Assert.Equal("automatic",await sql.ExecuteScalarAsync<string>("SELECT confirmation_mode FROM conversation_members"));
        await Assert.ThrowsAsync<PostgresException>(()=>sql.ExecuteAsync("UPDATE conversation_members SET confirmation_mode='invalid'"));
    });

    [PostgreSqlFact]
    public Task Pdf_upgrade_adds_missing_columns_and_preserves_existing_conversation_files() => InEmptyDatabase(async cs =>
    {
        await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
        await using var db=new Database(cs);await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        var chat=Guid.NewGuid();var file=Guid.NewGuid();var attachment=Guid.NewGuid();
        await sql.ExecuteAsync("""
          ALTER TABLE agent_proposals DROP COLUMN prepared_file_id;
          ALTER TABLE conversation_files DROP COLUMN origin_json CASCADE;
          INSERT INTO agent_conversations(id,company_id,owner_id,title,security_stamp) SELECT @chat,company_id,id,'Existing chat','' FROM users WHERE login='admin';
          INSERT INTO stored_files(id,company_id,name,content_type,size,sha256) SELECT @file,company_id,'existing.pdf','application/pdf',1,repeat('A',64) FROM users WHERE login='admin';
          INSERT INTO conversation_files(id,company_id,conversation_id,sequence,created_by,file_id) SELECT @attachment,company_id,@chat,1,id,@file FROM users WHERE login='admin';
          """,new{chat,file,attachment});
        await db.MigrateAsync();await db.MigrateAsync();
        Assert.Equal("existing.pdf",await sql.ExecuteScalarAsync<string>("SELECT name FROM conversation_files_read WHERE id=@attachment",new{attachment}));
        Assert.Equal("{}",await sql.ExecuteScalarAsync<string>("SELECT origin_json::text FROM conversation_files_read WHERE id=@attachment",new{attachment}));
        Assert.False(await sql.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_name='agent_proposals' AND column_name='prepared_file_id')"));
    });

    [PostgreSqlFact]
    public Task Mention_notice_upgrade_keeps_existing_notices_and_is_repeatable() => InEmptyDatabase(async cs =>
    {
        await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
        await using var db=new Database(cs);await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        await sql.ExecuteAsync("""
          ALTER TABLE conversation_notices DROP COLUMN turn_id CASCADE;
          INSERT INTO agent_conversations(id,company_id,owner_id,title,security_stamp,kind) SELECT gen_random_uuid(),company_id,id,'Existing group','','group' FROM users WHERE login='admin';
          INSERT INTO conversation_notices(id,company_id,user_id,conversation_id,kind) SELECT gen_random_uuid(),company_id,owner_id,id,'direct' FROM agent_conversations;
          """);
        await db.MigrateAsync();await db.MigrateAsync();
        Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM conversation_notices WHERE kind='direct' AND turn_id IS NULL"));
        Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT to_regclass('conversation_mention_recipient') IS NOT NULL"));
        Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM pg_constraint WHERE conname='conversation_notices_turn_fkey'"));
    });

    [PostgreSqlFact]
    public Task Sku_image_upgrade_preserves_model_cover_and_leaves_existing_skus_on_fallback() => InEmptyDatabase(async cs =>
    {
        await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
        await using var db=new Database(cs);await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        var category=Guid.NewGuid();var product=Guid.NewGuid();var file=Guid.NewGuid();var image=Guid.NewGuid();var sku=Guid.NewGuid();
        await sql.ExecuteAsync("""
          INSERT INTO product_categories(id,company_id,name) SELECT @category,company_id,'Pictures' FROM users WHERE login='admin';
          INSERT INTO products(id,company_id,category_id,code,name,unit,created_by,updated_by) SELECT @product,company_id,@category,'PIC','Existing product','台',id,id FROM users WHERE login='admin';
          INSERT INTO product_specifications(id,company_id,product_id,code,name,is_default,values_json) SELECT @sku,company_id,@product,'PIC-SKU','Existing SKU',true,'[]' FROM users WHERE login='admin';
          INSERT INTO stored_files(id,company_id,name,content_type,size,sha256) SELECT @file,company_id,'photo.png','image/png',1,repeat('0',64) FROM users WHERE login='admin';
          INSERT INTO product_images(id,company_id,product_id,file_id,caption,is_cover,created_by) SELECT @image,company_id,@product,@file,'Original caption',true,id FROM users WHERE login='admin';
          """,new{category,product,file,image,sku});
        await db.MigrateAsync();await db.MigrateAsync();
        Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT is_shared AND is_cover FROM product_images_read WHERE id=@image",new{image}));
        Assert.Equal("Original caption",await sql.ExecuteScalarAsync<string>("SELECT caption FROM product_images WHERE id=@image",new{image}));
        Assert.Null(await sql.ExecuteScalarAsync<Guid?>("SELECT image_id FROM product_specifications WHERE id=@sku",new{sku}));
        await Assert.ThrowsAsync<PostgresException>(()=>sql.ExecuteAsync("UPDATE product_images SET is_shared=false WHERE id=@image",new{image}));
    });

    [PostgreSqlFact]
    public Task Reasoning_upgrade_preserves_existing_revision_and_defaults_to_provider() => InEmptyDatabase(async cs =>
    {
        await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
        await using var db=new Database(cs);await db.BootstrapAsync("admin","管理员","long-test-password");
        await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        var endpoint=Guid.NewGuid();var revision=Guid.NewGuid();
        await sql.ExecuteAsync("""
            INSERT INTO model_endpoints(id,company_id,current_revision,created_by)
            SELECT @endpoint,company_id,1,id FROM users WHERE login='admin';
            INSERT INTO model_endpoint_versions(id,company_id,endpoint_id,revision,name,base_url,model,context_window,tools,images,ciphertext,created_by)
            SELECT @revision,company_id,@endpoint,1,'Existing model','https://model.example/v1','fixture',131072,true,false,'stored-ciphertext',id FROM users WHERE login='admin';
            UPDATE model_endpoints SET active_version_id=@revision WHERE id=@endpoint;
            """,new{endpoint,revision});
        await db.MigrateAsync();await db.MigrateAsync();
        Assert.Equal("",await sql.ExecuteScalarAsync<string>("SELECT reasoning_effort FROM model_endpoint_versions WHERE id=@revision",new{revision}));
        Assert.Equal(131072,await sql.ExecuteScalarAsync<int>("SELECT context_window FROM model_endpoint_versions WHERE id=@revision",new{revision}));
        Assert.Equal("stored-ciphertext",await sql.ExecuteScalarAsync<string>("SELECT ciphertext FROM model_endpoint_versions WHERE id=@revision",new{revision}));
        Assert.Equal(revision,await sql.ExecuteScalarAsync<Guid>("SELECT active_version_id FROM model_endpoints WHERE id=@endpoint",new{endpoint}));
        Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM model_endpoint_versions"));
        await Assert.ThrowsAsync<PostgresException>(()=>sql.ExecuteAsync("UPDATE model_endpoint_versions SET reasoning_effort='invalid' WHERE id=@revision",new{revision}));
    });

    [PostgreSqlFact]
    public Task File_lifecycle_upgrade_preserves_deployed_baseline_data_and_defers_existing_orphans() => InEmptyDatabase(async cs =>
    {
        await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
        await using var db=new Database(cs);await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        var company=Guid.NewGuid();var file=await db.Files.WriteAsync(new MemoryStream(new byte[]{1,2,3}));
        await sql.ExecuteAsync("INSERT INTO companies VALUES(@company,'Existing company'); INSERT INTO stored_files(id,company_id,name,content_type,size,sha256,created_at) VALUES(@Id,@company,'old.txt','text/plain',@Size,@Sha256,now()-interval '3 days')",new{company,file.Id,file.Size,file.Sha256});
        File.SetLastWriteTimeUtc(db.Files.PathFor(file.Id),DateTime.UtcNow.AddDays(-3));
        await db.MigrateAsync();await db.MigrateAsync();
        Assert.Equal("Existing company",await sql.ExecuteScalarAsync<string>("SELECT name FROM companies WHERE id=@company",new{company}));
        Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT cleanup_after IS NULL FROM stored_files WHERE id=@Id",file));
        Assert.Equal(0,await new FileCleanupService(db).CleanUnreferencedAsync());
        Assert.True(File.Exists(db.Files.PathFor(file.Id)));
        Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT cleanup_after>now()+interval '23 hours' FROM stored_files WHERE id=@Id",file));
        Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM schemaversions WHERE scriptname=@BaselineName",new{BaselineName=DatabaseMigrator.PreviousBaseline}));
    });

    [PostgreSqlFact]
    public Task Fresh_database_and_concurrent_retries_use_only_DbUp_history() => InEmptyDatabase(async cs =>
    {
        await using var db = new Database(cs);
        await Task.WhenAll(Task.Run(db.MigrateAsync), Task.Run(db.MigrateAsync));
        await db.MigrateAsync();
        await using var sql = new NpgsqlConnection(cs);
        Assert.Equal(typeof(Database).Assembly.GetManifestResourceNames().Count(n => n.Contains(".Migrations.") && n.EndsWith(".sql")), await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM schemaversions"));
        Assert.Equal(typeof(Database).Assembly.GetManifestResourceNames().Count(n => n.Contains(".Migrations.") && n.EndsWith(".sql")), await sql.ExecuteScalarAsync<int>("SELECT count(DISTINCT scriptname) FROM schemaversions"));
        Assert.False(await sql.ExecuteScalarAsync<bool>("SELECT to_regclass('schema_migrations') IS NOT NULL OR to_regclass('schema_migrations_legacy') IS NOT NULL"));
    });

    [PostgreSqlFact]
    public Task Failed_batch_rolls_back_schema_data_and_journal_then_can_retry() => InEmptyDatabase(async cs =>
    {
        var first = new SqlScript("001_probe.sql", "CREATE TABLE upgrade_probe(id integer PRIMARY KEY); INSERT INTO upgrade_probe VALUES(1);");
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseMigrator.UpgradeAsync(cs, [first, new("002_probe.sql", "INSERT INTO missing_table VALUES(1);")]));
        await using var sql = new NpgsqlConnection(cs);
        Assert.False(await sql.ExecuteScalarAsync<bool>("SELECT to_regclass('upgrade_probe') IS NOT NULL"));
        Assert.False(await sql.ExecuteScalarAsync<bool>("SELECT to_regclass('schemaversions') IS NOT NULL"));
        SqlScript[] valid = [first, new("002_probe.sql", "INSERT INTO upgrade_probe VALUES(2);")];
        await DatabaseMigrator.UpgradeAsync(cs, valid); await DatabaseMigrator.UpgradeAsync(cs, valid);
        Assert.Equal(2, await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM upgrade_probe"));
        Assert.Equal(2, await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM schemaversions"));
    });

    [PostgreSqlFact]
    public Task Nonempty_database_without_baseline_is_rejected_without_changing_data_or_history() => InEmptyDatabase(async cs =>
    {
        await DatabaseMigrator.UpgradeAsync(cs, [new("previous.sql", "CREATE TABLE existing_data(id integer PRIMARY KEY); INSERT INTO existing_data VALUES(7);")]);
        await using var sql = new NpgsqlConnection(cs);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseMigrator.UpgradeAsync(cs));
            Assert.Contains("初始化基线", error.Message);
            Assert.Contains("仅支持空库", error.Message);
            Assert.Equal(7, await sql.ExecuteScalarAsync<int>("SELECT id FROM existing_data"));
            Assert.False(await sql.ExecuteScalarAsync<bool>("SELECT to_regclass('public.companies') IS NOT NULL"));
            if (attempt == 0)
            {
                Assert.Equal("previous.sql", await sql.QuerySingleAsync<string>("SELECT scriptname FROM schemaversions"));
                await sql.ExecuteAsync("DROP TABLE schemaversions");
            }
            else Assert.False(await sql.ExecuteScalarAsync<bool>("SELECT to_regclass('public.schemaversions') IS NOT NULL"));
        }
    });

    [PostgreSqlFact]
    public Task Baseline_database_rejects_unrecognized_journal_rows_without_removing_them() => InEmptyDatabase(async cs =>
    {
        await DatabaseMigrator.UpgradeAsync(cs);
        await using var sql = new NpgsqlConnection(cs);
        await sql.ExecuteAsync("INSERT INTO schemaversions(scriptname,applied) VALUES('previous.sql','2026-10-01')");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>DatabaseMigrator.UpgradeAsync(cs));
        Assert.Equal(1, await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM schemaversions WHERE scriptname=@BaselineName", new { DatabaseMigrator.BaselineName }));
        Assert.Equal(new DateTime(2026, 10, 1), await sql.ExecuteScalarAsync<DateTime>("SELECT applied FROM schemaversions WHERE scriptname='previous.sql'"));
    });

    internal static async Task InitializePreviousBaselineAsync(string cs)
    {
        using var source = typeof(DbUpMigrationTests).Assembly.GetManifestResourceStream("LegacyInitial.sql")!;
        using var reader = new StreamReader(source);
        await DatabaseMigrator.UpgradeAsync(cs, [new(DatabaseMigrator.PreviousBaseline, await reader.ReadToEndAsync())]);
    }

    // These fixtures deliberately roll back one historical change before testing its upgrade.
    internal static Task InPreviousDatabase(Func<string, Task> action) => InEmptyDatabase(async cs =>
    {
        await InitializePreviousBaselineAsync(cs);
        await using var db = new Database(cs);
        await db.MigrateAsync();
        await action(cs);
    });

    [PostgreSqlFact]
    public Task Mixed_baselines_are_rejected_without_rewriting_history() => InDatabase(async cs =>
    {
        await using var sql = new NpgsqlConnection(cs);
        await sql.ExecuteAsync("INSERT INTO schemaversions(scriptname,applied) VALUES(@name,now())", new { name=DatabaseMigrator.PreviousBaseline });
        await using var db = new Database(cs);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>db.MigrateAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(()=>db.CheckSchemaAsync());
        Assert.Equal(2, await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM schemaversions"));
    });

    internal static Task InDatabase(Func<string, Task> action) => InDatabase(action, true);
    internal static Task InEmptyDatabase(Func<string, Task> action) => InDatabase(action, false);
    internal static async Task InAgentDatabase(Func<string, Task> action)
    {
        await using var admin = new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN")); await admin.OpenAsync();
        var connection = await TestDatabaseTemplate.CloneAgentAsync(admin) ?? await TestDatabaseTemplate.CloneMigratedAsync(admin);
        try { await action(connection); }
        finally { await TestDatabaseTemplate.DropAsync(admin, connection); }
    }
    static async Task InDatabase(Func<string, Task> action,bool migrated)
    {
        await using var admin = new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN")); await admin.OpenAsync();
        var connection = migrated ? await TestDatabaseTemplate.CloneMigratedAsync(admin) : await TestDatabaseTemplate.CreateEmptyAsync(admin);
        try { await action(connection); }
        finally { await TestDatabaseTemplate.DropAsync(admin, connection); }
    }
}
