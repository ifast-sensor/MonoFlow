using System.Security.Cryptography;
using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;

namespace MonoFlow.Infrastructure;

public sealed partial class Database : IUnitOfWork, IAsyncDisposable
{
    static Database() => SqlMapper.AddTypeHandler(new DateOnlyHandler());
    public NpgsqlDataSource Source { get; }
    // NpgsqlDataSource.ConnectionString omits credentials; dedicated connections need the configured value.
    internal string ConnectionString { get; }
    public LocalFileStorage Files{get;}
    ApplicationInstanceLock? instanceLock;
    readonly OperationGate operations=new();
    public IDisposable EnterOperation()=>operations.Enter();
    public async Task QuiesceAsync(CancellationToken token)
    {
        await operations.CloseAndDrainAsync(token);
        if(instanceLock is not null)await instanceLock.DisposeAsync();
        await Source.DisposeAsync();
    }
    public Database(string connectionString,LocalFileStorage? files=null)
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        ConnectionString = connectionString;
        Source = NpgsqlDataSource.Create(connectionString);
        Files=files??new LocalFileStorage(Path.Combine(Path.GetTempPath(),"monoflow-files",Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(connectionString))).ToLowerInvariant()));
    }
    public Task<T> QueryAsync<T>(Func<IWorkspace, Task<T>> action) => TransactionAsync(action,System.Data.IsolationLevel.RepeatableRead,true);
    public Task<T> RunAsync<T>(Func<IWorkspace, Task<T>> action) => TransactionAsync(action,System.Data.IsolationLevel.Serializable);
    public Task<T> RunBusinessAsync<T>(Func<IWorkspace, Task<T>> action) => TransactionAsync(action,System.Data.IsolationLevel.ReadCommitted);
    private async Task<T> TransactionAsync<T>(Func<IWorkspace, Task<T>> action,System.Data.IsolationLevel isolation,bool readOnly=false)
    {
        var timing=System.Diagnostics.Stopwatch.StartNew();
        using var operation=EnterOperation();
        instanceLock?.RequireHeld();
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(isolation);
        var phase="upgrade_gate";
        try
        {
            if(readOnly)await connection.ExecuteAsync("SET TRANSACTION READ ONLY",transaction:transaction);
            await DatabaseLocks.EnterAsync(connection,transaction,DatabaseLocks.Upgrade);
            phase="cleanup_gate";
            // 文件整理持有独占锁时，写入和文件读取最多等待 5 秒；纯查询不参与这把锁。
            // 之后的销售锁仍按原样等待，不改变业务写入的排队语义。
            if(!readOnly)await DatabaseLocks.EnterAsync(connection,transaction,DatabaseLocks.Files);
            phase="transaction";
            var result = await action(new Workspace(connection, transaction,Files,Source,readOnly));
            instanceLock?.RequireHeld();
            await transaction.CommitAsync(); return result;
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // 约束名只进服务日志，不记录 SQL、冲突值或供应商异常正文。
            Console.Error.WriteLine($"[database] constraint conflict state={ex.SqlState} table={ex.TableName} constraint={ex.ConstraintName}");
            throw ex.ConstraintName switch {
                "customers_company_id_code_key" => new RuleViolation("客户编码已被使用，请更换编码。","customer_code_conflict"),
                "agent_one_pending_proposal" => new RuleViolation("提案保存仍受旧版会话唯一约束限制，请更新服务并执行数据库迁移后重试。","proposal_schema_conflict"),
                "agent_proposals_draft_turn" or "agent_proposals_pkey" or "agent_proposals_company_id_id_key" => new RuleViolation("提案保存冲突，请核对当前提案及最新校验值后重试。","proposal_conflict"),
                "agent_one_continuation" => new RuleViolation("该提案已有确认正在处理，请等待处理结束。","proposal_conflict"),
                _ => new RuleViolation("编码、名称或默认项重复，请核对后重新保存。")
            };
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        { Console.Error.WriteLine($"[database] lock_timeout phase={phase} read_only={readOnly} elapsed_ms={timing.ElapsedMilliseconds} trace={System.Diagnostics.Activity.Current?.Id}");throw TransientViolation(ex,"maintenance_busy",phase=="upgrade_gate"?"系统正在升级维护，请稍后重试。":"数据库锁暂时不可用，请稍后重试。"); }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
        { Console.Error.WriteLine($"[database] transient state={ex.SqlState} isolation={isolation} trace={System.Diagnostics.Activity.Current?.Id}");throw TransientViolation(ex,"data_conflict","数据库事务发生临时冲突，请稍后重试。"); }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.CheckViolation)
        { throw new RuleViolation("数据关联或字段校验失败，请重新加载后核对。"); }
        finally{if(timing.ElapsedMilliseconds>=1000)Console.Error.WriteLine($"[database] isolation={isolation} elapsed_ms={timing.ElapsedMilliseconds} trace={System.Diagnostics.Activity.Current?.Id}");}
    }
    internal static RuleViolation TransientViolation(PostgresException error,string code,string message)
    {
        var result=new RuleViolation(message,code);result.Data["databaseState"]=error.SqlState;
        if(error.Data["businessContext"] is {} context)result.Data["businessContext"]=context;
        return result;
    }
    // The hosted workers and the in-memory agent run dictionary assume one process per database: two instances would
    // each hold their own view of the same queues. A session-level advisory lock is held on a dedicated connection,
    // and PostgreSQL releases it the moment that connection dies, so a killed or crashed instance never blocks the
    // next start. The key is split by database name so a developer's second schema is not locked out by the first.
    public async Task<ApplicationInstanceLock> OpenInstanceLockAsync()
    {
        var connection=new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString){Pooling=false}.ConnectionString);
        try
        {
            await connection.OpenAsync();
            if(!await connection.ExecuteScalarAsync<bool>("SELECT pg_try_advisory_lock(723628154,hashtext(current_database()))"))
                // The message has to serve both audiences: on a server the old unit is one command away, while a
                // developer's second instance is usually a terminal they forgot about.
                throw new InvalidOperationException("这个数据库上已有 MonoFlow 实例在运行，同一数据库只能启动一个应用进程（后台任务与小易运行表都按单进程设计）。服务器：sudo systemctl stop monoflow 后再启动；本地开发：关掉另一个 dotnet run 终端，或先用 lsof -ti:5188 5189 找出占用的进程再停止。");
            return instanceLock=new ApplicationInstanceLock(
                token=>connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
                    SELECT EXISTS(SELECT 1 FROM pg_locks WHERE locktype='advisory' AND pid=pg_backend_pid()
                      AND classid=723628154 AND objid::bigint=(hashtext(current_database())::bigint & 4294967295)
                      AND objsubid=2 AND granted)
                    """,commandTimeout:3,cancellationToken:token)),
                ()=>connection.DisposeAsync());
        }
        catch { await connection.DisposeAsync(); throw; }
    }
    // Used before starting workers and by restore preflight. Never migrates, seeds or marks history.
    public async Task CheckSchemaAsync(CancellationToken token=default)
    {
        using var operation=EnterOperation();
        await using var connection=await Source.OpenConnectionAsync(token);
        var history=await connection.QueryAsync<string>(new CommandDefinition("SELECT scriptname FROM public.schemaversions",commandTimeout:5,cancellationToken:token));
        DatabaseMigrator.ValidateAppliedMigrations(history);
    }
    public async Task MigrateAsync()
    {
        await DatabaseMigrator.UpgradeAsync(ConnectionString);
        await using var c = await Source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("SELECT pg_advisory_xact_lock_shared(723628152); SELECT pg_advisory_xact_lock(723628150);", transaction: tx);
        foreach (var p in PermissionCatalog.All)
            await c.ExecuteAsync("INSERT INTO permissions VALUES(@Code,@Label,@Scoped) ON CONFLICT(code) DO UPDATE SET label=excluded.label, scoped=excluded.scoped", new { p.Code, p.Label, p.Scoped }, tx);
        await tx.CommitAsync();
    }
    public async Task BootstrapAsync(string login, string name, string password)
    {
        if (password.Length is < 12 or > 128) throw new RuleViolation("初始密码须为 12–128 位。");
        login = Rules.Code(login).ToLowerInvariant(); name = Rules.Required(name, "管理员姓名", 80);
        await using var c = await Source.OpenConnectionAsync(); await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("SELECT pg_advisory_xact_lock_shared(723628152); SELECT pg_advisory_xact_lock(723628151)", transaction: tx);
        if (await c.ExecuteScalarAsync<int>("SELECT count(*) FROM users", transaction: tx) != 0) throw new RuleViolation("已存在账号，不能重复初始化管理员。");
        var company = Guid.NewGuid(); var user = Guid.NewGuid(); var admin = Guid.NewGuid(); var master = Guid.NewGuid();
        await c.ExecuteAsync("INSERT INTO companies VALUES(@company,'易单'); INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@user,@company,@login,@name,@hash); INSERT INTO roles(id,company_id,name) VALUES(@admin,@company,'系统管理员'),(@master,@company,'业务数据管理员');", new { company, user, login, name, hash = Passwords.Hash(password), admin, master }, tx);
        // Special document deletion stays unassigned on first install; an administrator grants it to a named role.
        await c.ExecuteAsync("INSERT INTO role_grants SELECT @company,@admin,code,'All' FROM permissions WHERE (code LIKE 'system.%' AND code<>@special) OR code='business.setting'; INSERT INTO role_grants SELECT @company,@master,code,'All' FROM permissions WHERE code NOT LIKE 'system.%' AND code<>'business.setting'; INSERT INTO user_roles VALUES(@company,@user,@admin),(@company,@user,@master)", new { company, user, admin, master, special=DeleteKinds.SpecialDeletePermission }, tx);
        await c.ExecuteAsync("INSERT INTO audit_log(company_id,actor_id,action,resource_id,details,safe_details) VALUES(@company,@user,'bootstrap',@user,'初始账号显式分配系统管理员及业务数据管理员角色','初始化账号')", new { company, user }, tx);
        await tx.CommitAsync();
    }
    public ValueTask DisposeAsync() => Source.DisposeAsync();
}
public static class Passwords
{
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16); var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);
        return $"v1.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(key)}";
    }
    public static bool Verify(string password, string encoded)
    {
        try
        {
            var fields = encoded.Split('.'); if (fields.Length != 3 || fields[0] != "v1") return false;
            var expected = Convert.FromBase64String(fields[2]); var key = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(fields[1]), 600_000, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(key, expected);
        }
        catch (FormatException) { return false; }
    }
}
public sealed partial class AuthenticationService(Database db) : IAuthenticationService
{
    private static readonly string DummyHash = Passwords.Hash(Guid.NewGuid().ToString());
    public async Task<(Guid Id, string Name, long Version)?> LoginAsync(string login, string password)
    {
        using var operation=db.EnterOperation();
        if (login.Length > 60 || password.Length > 128) return null;
        await using var c = await db.Source.OpenConnectionAsync(); await using var tx = await c.BeginTransactionAsync();
        var row = await c.QuerySingleOrDefaultAsync<LoginRow>("SELECT * FROM users WHERE login=@login FOR UPDATE", new { login = login.Trim().ToLowerInvariant() }, tx);
        var valid = Passwords.Verify(password, row?.PasswordHash ?? DummyHash);
        if (row is null) return null;
        if (!row.Active || row.LockedUntil > DateTime.UtcNow || row.CustomerId.HasValue && !await c.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM customers WHERE company_id=@CompanyId AND id=@CustomerId AND active)",row,tx)) return null;
        if (!valid)
        {
            await c.ExecuteAsync("UPDATE users SET failures=failures+1,locked_until=CASE WHEN failures+1>=5 THEN now()+interval '15 minutes' ELSE NULL END WHERE id=@Id", row, tx);
            await c.ExecuteAsync("INSERT INTO audit_log(company_id,actor_id,action,resource_id,details,safe_details) VALUES(@CompanyId,@Id,'login.denied',@Id,'登录失败','登录失败')", row, tx);
            await tx.CommitAsync(); return null;
        }
        await c.ExecuteAsync("UPDATE users SET failures=0,locked_until=NULL WHERE id=@Id; INSERT INTO audit_log(company_id,actor_id,action,resource_id,details,safe_details) VALUES(@CompanyId,@Id,'login',@Id,'登录成功','登录成功')", row, tx);
        await tx.CommitAsync(); return (row.Id, row.Name, row.SecurityVersion);
    }
    public async Task<bool> IsActiveAsync(Guid userId, long version)
    { using var operation=db.EnterOperation();await using var c = await db.Source.OpenConnectionAsync(); return await c.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT 1 FROM users u WHERE u.id=@userId AND u.active AND u.deleted_at IS NULL AND u.security_version=@version AND (u.customer_id IS NULL OR EXISTS(SELECT 1 FROM customers c WHERE c.company_id=u.company_id AND c.id=u.customer_id AND c.active)))", new { userId, version }); }
    private sealed class LoginRow
    {
        public Guid Id { get; set; }
        public Guid? CustomerId { get; set; }
        public Guid CompanyId { get; set; }
        public string Name { get; set; } = ""; public string PasswordHash { get; set; } = ""; public bool Active { get; set; }
        public long SecurityVersion { get; set; }
        public DateTime? LockedUntil { get; set; }
    }
}
