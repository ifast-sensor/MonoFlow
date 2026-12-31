using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using IAuthenticationService = MonoFlow.Application.IAuthenticationService;
using AuthenticationService = MonoFlow.Infrastructure.AuthenticationService;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using MonoFlow.Application;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using MonoFlow.Web.Components;
using NLog.Extensions.Logging;

if(args.Length==2&&args[0]=="--process-pdf"){Environment.ExitCode=PdfEditWorker.Run(args[1]);return;}
if(args.Length==3&&args[0]=="--render-conversation-page"&&int.TryParse(args[2],out var imagePage)){Environment.ExitCode=IsolatedKnowledgePdfExtractor.RenderWorker(args[1],imagePage);return;}
if(args.Length==3&&args[0]=="--render-vision-page"&&int.TryParse(args[2],out var visionPage)){Environment.ExitCode=IsolatedKnowledgePdfExtractor.RenderVisionWorker(args[1],visionPage);return;}
if(args.Length==3&&args[0]=="--extract-knowledge-slice"&&int.TryParse(args[2],out var startPage)){Environment.ExitCode=IsolatedKnowledgePdfExtractor.Worker(args[1],startPage);return;}
if(args.Length==2&&args[0]=="--extract-knowledge-pdf"){Environment.ExitCode=IsolatedKnowledgePdfExtractor.Worker(args[1]);return;}
if(args.FirstOrDefault()=="--export-production-json"){Environment.ExitCode=ProductionSettings.Export(args.Skip(1).ToArray());return;}

var builder = WebApplication.CreateBuilder(args.FirstOrDefault()=="--server-recovery"?[]:args);
// NLog 只接管输出端；业务代码继续使用 ILogger，日志落在运行目录的 Logs/yyyy-MM-dd 文件。
var nlogConfig=Path.Combine(builder.Environment.ContentRootPath,"nlog.config");
if(File.Exists(nlogConfig))
{
    try{builder.Logging.ClearProviders();builder.Logging.AddNLog(nlogConfig);}
    catch(Exception ex){Console.Error.WriteLine($"NLog configuration failed: {ex.GetType().Name}");builder.Logging.ClearProviders();builder.Logging.AddSimpleConsole();}
}
// The isolated PostgreSQL recovery worker receives its explicit connection via the environment.
if(builder.Environment.IsProduction()&&!args.Contains("--prepare-server-recovery"))ProductionSettings.AddServerFile(builder.Configuration,builder.Environment.ContentRootPath);
if(args.FirstOrDefault()=="--server-recovery")
{
    Environment.ExitCode=await ServerRecoveryHost.RunCommandAsync(args.Skip(1).ToArray(),builder.Configuration,typeof(Program).Assembly.Location);return;
}
// Standalone recovery must work when the live database, storage or key ring is unavailable.
// Return before DI, migrations, HTTP hosting and workers; no production configuration is changed.
if(args.Contains("--restore-recovery")||args.Contains("--check-recovery-bundle")||args.Contains("--prepare-server-recovery")||args.Contains("--verify-recovery-result"))
{
    var bundle=builder.Configuration["Recovery:Bundle"]??throw new InvalidOperationException("Set Recovery__Bundle");
    if(args.Contains("--check-recovery-bundle"))
    {
        var files=await BackupService.ValidateRecoveryBundleAsync(bundle);
        Console.WriteLine($"Backup checksums verified: {files.Count} files. Database restore has not been executed.");return;
    }
    if(args.Contains("--verify-recovery-result"))
    {
        await BackupService.VerifyRecoveryResultAsync(bundle,builder.Configuration["Recovery:Result"]??throw new InvalidOperationException("Set Recovery__Result"),builder.Configuration.GetConnectionString("MonoFlow")!);return;
    }
    Console.WriteLine(await BackupService.RestoreForRecoveryAsync(bundle,
        builder.Configuration["Recovery:Directory"]??throw new InvalidOperationException("Set Recovery__Directory"),
        builder.Configuration["Recovery:AdminConnection"]??throw new InvalidOperationException("Set Recovery__AdminConnection for this process only"),
        builder.Configuration.GetConnectionString("MonoFlow")??throw new InvalidOperationException("Set ConnectionStrings__MonoFlow with the runtime account"),prepareOnly:args.Contains("--prepare-server-recovery")));
    return;
}
var maintenancePath=builder.Configuration["Recovery:MaintenancePath"]??new LinuxInstallationPaths(builder.Configuration).MaintenancePath;
var recoveryState=RecoveryStateStore.ReadMaintenance(maintenancePath);
if(recoveryState is not null&&args.Any(a=>a is "--backup" or "--verify-restore" or "--migrate" or "--bootstrap" or "--clean-files"))
    throw new InvalidOperationException("Recovery maintenance is active; standalone business commands are disabled.");
if(recoveryState is not null&&recoveryState.Phase!="starting")
{await ApplicationMaintenance.RunMaintenanceOnlyAsync(args,maintenancePath);return;}
try
{
var connection = builder.Configuration.GetConnectionString("MonoFlow");
if (string.IsNullOrWhiteSpace(connection)) throw new InvalidOperationException(
    "Configure ConnectionStrings:MonoFlow in appsettings.Development.json locally or appsettings.Production.json beside appsettings.json on the server; ConnectionStrings__MonoFlow remains an environment override.");
var backupDirectorySetting=builder.Configuration["Backup:Directory"];
var backupDirectory=string.IsNullOrWhiteSpace(backupDirectorySetting)
    ?Path.GetFullPath("../../artifacts/backups",builder.Environment.ContentRootPath)
    :Path.GetFullPath(backupDirectorySetting,AppContext.BaseDirectory);
var developmentFileRoot=Path.GetFullPath("../../.runtime/files",builder.Environment.ContentRootPath);
var fileStorageRoot=builder.Configuration["Storage:Root"]??"";
if (string.IsNullOrWhiteSpace(fileStorageRoot))
{
 // Same fail-closed rule as the two key rings: a fallback root silently moves uploads out of the
 // directory the deployment backs up, so the next restore is short files with no warning at all.
 if (!builder.Environment.IsDevelopment()) throw new InvalidOperationException("Storage__Root 未配置。Production 不允许回退到开发目录，否则上传文件会落在部署备份范围之外；请由部署脚本生成安装目录下的 config/monoflow.env。");
 fileStorageRoot = Path.Combine(developmentFileRoot,new Npgsql.NpgsqlConnectionStringBuilder(connection).Database!);
}
var fileStorage=new LocalFileStorage(fileStorageRoot);
builder.Services.AddSingleton(fileStorage);builder.Services.AddSingleton<IFileStorage>(fileStorage);
builder.Services.AddSingleton(new Database(connection,fileStorage));
builder.Services.AddSingleton(sp=>new ApplicationMaintenance(maintenancePath,sp,sp.GetRequiredService<ILogger<ApplicationMaintenance>>()));
builder.Services.AddSingleton<ApplicationReadinessCheck>();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler,MaintenanceCircuitHandler>();
builder.Services.AddHealthChecks().AddCheck<ApplicationReadinessCheck>("application");
builder.Services.AddSingleton<IUnitOfWork>(sp => sp.GetRequiredService<Database>());
builder.Services.AddSingleton<IAuthenticationService, AuthenticationService>();
builder.Services.AddScoped<CircuitUser>();
builder.Services.AddScoped<PersonalApiTokens>();
builder.Services.AddAgentAccess();
builder.Services.AddScoped<SessionStatus>();
builder.Services.AddScoped<CircuitConnectionState>();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler>(sp=>sp.GetRequiredService<CircuitConnectionState>());
builder.Services.AddScoped<AgentRunUser>();
builder.Services.AddScoped<ICurrentUser>(sp=>sp.GetRequiredService<AgentRunUser>());
builder.Services.AddScoped<WorkspaceService>();
builder.Services.AddScoped<CustomerActivityService>();
builder.Services.AddScoped<InterfaceLanguageService>();
builder.Services.AddScoped<SystemDisplaySettingsService>();
builder.Services.AddScoped<DocumentResourceSettingsService>();
var resourceHardware=DocumentResourceRuntime.DetectHardware();
var resourcePolicy=DocumentResourcePolicy.Recommend(resourceHardware);
builder.Services.AddSingleton(_=>new DocumentResourceRuntime(resourcePolicy,resourceHardware));
builder.Services.AddSingleton<IDocumentResourceRuntime>(sp=>sp.GetRequiredService<DocumentResourceRuntime>());
builder.Services.AddScoped<SystemOperationsService>();
builder.Services.AddSingleton<ISystemRuntimeProbe>(sp=>new SystemRuntimeProbe(fileStorage,backupDirectory,sp.GetRequiredService<DocumentResourceRuntime>(),sp.GetRequiredService<IKnowledgeEmbedding>()));
builder.Services.AddSingleton<FileCleanupService>();
builder.Services.AddSingleton<IFileCleanupBackend>(sp=>sp.GetRequiredService<FileCleanupService>());
builder.Services.AddSingleton<FileCleanupWorker>();
builder.Services.AddSingleton<IHostedService>(sp=>new BusinessWorker(sp.GetRequiredService<FileCleanupWorker>(),sp.GetRequiredService<ApplicationMaintenance>()));
builder.Services.AddScoped<IFileMaintenance,FileMaintenanceService>();
builder.Services.AddScoped<DocumentNumberService>();
builder.Services.AddScoped<DocumentFlowService>();
builder.Services.AddScoped<DocumentActionService>();
builder.Services.AddScoped<UiText>();
builder.Services.AddScoped<OperationNotices>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<WebAssetVersions>();
builder.Services.AddSingleton<LanguageNotifications>();
builder.Services.AddScoped<SalesService>();
builder.Services.AddScoped<DocumentCorrectionService>();
builder.Services.AddScoped<ShipmentService>();
builder.Services.AddScoped<LoanService>();
builder.Services.AddScoped<ServiceCompletionService>();
builder.Services.AddScoped<DeliveryWorkService>();
builder.Services.AddScoped<FulfillmentExceptionService>();
builder.Services.AddScoped<ContractService>();
builder.Services.AddScoped<ContractInvoiceService>();
builder.Services.AddScoped<ContractReceiptService>();
builder.Services.AddScoped<SigningPartyService>();
builder.Services.AddScoped<AttachmentService>();
builder.Services.AddScoped<KnowledgeService>();
builder.Services.AddScoped<KnowledgeCorrectionService>();
var pageCachePolicy = new MonoFlow.Domain.KnowledgePageCachePolicy(
 builder.Configuration.GetValue("Knowledge:PageCache:Enabled",true),
 builder.Configuration.GetValue<long>("Knowledge:PageCache:MaximumBytes",536870912),
 builder.Configuration.GetValue("Knowledge:PageCache:MaximumPages",1000),
 builder.Configuration.GetValue("Knowledge:PageCache:RetentionDays",7));
pageCachePolicy.Validate();
builder.Services.AddSingleton(pageCachePolicy);
builder.Services.AddSingleton<KnowledgePageImageCache>();
builder.Services.AddSingleton<KnowledgePageCacheWorker>();
builder.Services.AddSingleton<IHostedService>(sp=>new BusinessWorker(sp.GetRequiredService<KnowledgePageCacheWorker>(),sp.GetRequiredService<ApplicationMaintenance>()));
builder.Services.AddSingleton<IKnowledgePdfExtractor>(sp=>new IsolatedKnowledgePdfExtractor(Environment.ProcessPath!,Path.GetFileNameWithoutExtension(Environment.ProcessPath)=="dotnet"?typeof(Program).Assembly.Location:null,modelDirectory:builder.Configuration["Knowledge:OcrModelDirectory"],pageCache:sp.GetRequiredService<KnowledgePageImageCache>(),resources:sp.GetRequiredService<DocumentResourceRuntime>()));
builder.Services.AddSingleton<IDocumentPageRenderer>(sp=>(IDocumentPageRenderer)sp.GetRequiredService<IKnowledgePdfExtractor>());
builder.Services.AddSingleton<FilePreviewService>();
builder.Services.AddSingleton<IKnowledgeExtractor, KnowledgeExtractor>();
builder.Services.AddSingleton<KnowledgeProcessor>();
builder.Services.AddSingleton<KnowledgeChunker>();
builder.Services.AddSingleton<KnowledgeIndexer>();
builder.Services.AddSingleton<IKnowledgeEmbedding>(sp=>new LocalKnowledgeEmbedding(builder.Configuration["Knowledge:ModelPath"],sp.GetRequiredService<DocumentResourceRuntime>().Effective));
builder.Services.AddSingleton<AgentToolCatalog>();
builder.Services.AddSingleton<KnowledgeVectorWorker>();
builder.Services.AddSingleton<KnowledgeEmbeddingWorker>();
builder.Services.AddSingleton<IHostedService>(sp=>new BusinessWorker(sp.GetRequiredService<KnowledgeEmbeddingWorker>(),sp.GetRequiredService<ApplicationMaintenance>()));
builder.Services.AddSingleton<BusinessSearchProjector>();
builder.Services.AddSingleton<BusinessSearchIndexWorker>();
builder.Services.AddSingleton<BusinessSearchWorker>();
builder.Services.AddSingleton<IHostedService>(sp=>new BusinessWorker(sp.GetRequiredService<BusinessSearchWorker>(),sp.GetRequiredService<ApplicationMaintenance>()));
builder.Services.AddSingleton<KnowledgeWorker>();
builder.Services.AddSingleton<IHostedService>(sp=>new BusinessWorker(sp.GetRequiredService<KnowledgeWorker>(),sp.GetRequiredService<ApplicationMaintenance>()));
builder.Services.AddScoped<CollaborationService>();
builder.Services.AddScoped<BusinessInboxService>();
builder.Services.AddScoped<ConversationAttachmentService>();
builder.Services.AddScoped<ConversationDocumentService>();
builder.Services.AddSingleton<IImageOptimizer,ImageOptimizer>();
builder.Services.AddSingleton<IWordEditor,DocxEditor>();
builder.Services.AddSingleton<IExcelEditor,XlsxEditor>();
builder.Services.AddSingleton<IPdfEditor>(sp=>(IPdfEditor)sp.GetRequiredService<IKnowledgePdfExtractor>());
builder.Services.AddScoped<IDocumentPageUnderstanding,DocumentPageUnderstandingService>();
builder.Services.AddScoped<ConversationAssociationService>();
builder.Services.AddScoped<DocumentCommentService>();
builder.Services.AddSingleton<BusinessEventProcessor>();
builder.Services.AddSingleton<BusinessOutboxWorker>();
builder.Services.AddSingleton<IHostedService>(sp=>new BusinessWorker(sp.GetRequiredService<BusinessOutboxWorker>(),sp.GetRequiredService<ApplicationMaintenance>()));
builder.Services.AddScoped<ModelEndpointService>();
builder.Services.AddScoped<TemplateService>();
builder.Services.AddScoped<TemplateConversationService>();
builder.Services.AddScoped<TemplateDefaultService>();
builder.Services.AddScoped<TemplateTrialService>();
builder.Services.AddScoped<DocumentPrintService>();
builder.Services.AddScoped<AgentArtifactService>();
builder.Services.AddScoped<AgentService>();
builder.Services.AddScoped<AgentScheduledTaskService>();
builder.Services.AddHttpClient<WeixinClient>("weixin",client=>{client.Timeout=TimeSpan.FromSeconds(45);client.MaxResponseContentBufferSize=4*1024*1024;})
    .RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false});
builder.Services.AddSingleton<WeixinTyping>();
builder.Services.AddScoped<WeixinCardSummary>();
builder.Services.AddScoped<WeixinDelivery>();
builder.Services.AddSingleton<AgentRunService>();
builder.Services.AddHostedService(sp=>sp.GetRequiredService<AgentRunService>());
builder.Services.AddHostedService<WeixinWorker>();
builder.Services.AddSingleton<AgentReadRevisionWorker>();
builder.Services.AddSingleton<IHostedService>(sp=>new BusinessWorker(sp.GetRequiredService<AgentReadRevisionWorker>(),sp.GetRequiredService<ApplicationMaintenance>()));
builder.Services.AddSingleton<AgentScheduleWorker>();
builder.Services.AddSingleton<IHostedService>(sp=>new BusinessWorker(sp.GetRequiredService<AgentScheduleWorker>(),sp.GetRequiredService<ApplicationMaintenance>()));
builder.Services.AddSingleton<IAgentTokenCounter,AgentTokenCounter>();
builder.Services.AddSingleton<CollaborationProfileWorker>();
builder.Services.AddSingleton<IHostedService>(sp=>new BusinessWorker(sp.GetRequiredService<CollaborationProfileWorker>(),sp.GetRequiredService<ApplicationMaintenance>()));
builder.Services.AddHttpClient<IAgentModel, AgentModel>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(ModelHttpTransport.Create);
builder.Services.AddSingleton<IOfficeTemplateRenderer, OfficeTemplateRenderer>();
builder.Services.AddSingleton<IDocumentPdfRenderer, DocumentPdfRenderer>();
builder.Services.AddSingleton<IArtifactRenderer>(sp=>new ArtifactRenderers([new HtmlArtifactRenderer(),new PdfArtifactRenderer(),new WordArtifactRenderer(),new ExcelArtifactRenderer()]));
builder.Services.AddSingleton<ITemplateInspector, OfficeTemplateInspector>();
builder.Services.AddHttpClient<ITemplateAnalyzer, TemplateModelAnalyzer>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(ModelHttpTransport.Create);
// Key rings are explicit in Production: an ephemeral cookie ring logs every session out on restart,
// and a silently relocated model ring makes stored API keys undecryptable with no way back.
var isDevelopment = builder.Environment.IsDevelopment();
var modelKeyRoot = builder.Configuration["Security:ModelKeyRing"] ?? "";
if (string.IsNullOrWhiteSpace(modelKeyRoot))
{
    if (!isDevelopment) throw new InvalidOperationException("Security__ModelKeyRing 未配置。Production 不允许回退到开发目录，否则已保存的模型密钥无法解密；请由部署脚本生成安装目录下的 config/monoflow.env。");
    modelKeyRoot = Path.GetFullPath("../../.runtime/model-keys", builder.Environment.ContentRootPath);
}
builder.Services.AddSingleton<IModelSecretProtector>(new ModelSecretProtector(DataProtectionProvider.Create(new DirectoryInfo(modelKeyRoot), options => options.SetApplicationName("MonoFlow.ModelSecrets"))));
builder.Services.AddHttpClient<IModelCapabilityProbe, ModelCapabilityProbe>(client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(ModelHttpTransport.Create);

builder.Services.AddScoped<IBackupManagementService>(sp=>new BackupManagementService(sp.GetRequiredService<ICurrentUser>(),sp.GetRequiredService<Database>(),fileStorage,backupDirectory,builder.Configuration["Backup:RestoreAdminConnection"],sp.GetRequiredService<ILogger<BackupManagementService>>()));
builder.Services.AddScoped<ISqlMaintenanceService,SqlMaintenanceService>();
builder.Services.AddScoped<WorkspaceTabs>();
builder.Services.AddScoped<WorkspaceDrafts>();
builder.Services.AddScoped<ConversationOutbox>();
builder.Services.AddScoped<WorkspaceListState>();
builder.Services.AddRazorComponents().AddInteractiveServerComponents(options =>
{
    // 空闲标签页或网络切换后给用户留出恢复时间；超过后由重连提示引导重新加载。
    options.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(10);
});
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.LoginPath = "/login"; options.AccessDeniedPath = "/login";
    options.Cookie.Name = "MonoFlow.Auth"; options.Cookie.HttpOnly = true; options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    SessionEndpoints.ConfigureCookie(options);
});
// Deployment terminates TLS at the local reverse proxy; only loopback proxies are trusted.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;
});
var cookieKeyRoot = builder.Configuration["Security:CookieKeyRing"];
if (!string.IsNullOrWhiteSpace(cookieKeyRoot))
    builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(cookieKeyRoot)).SetApplicationName("MonoFlow.Web");
else if (!isDevelopment)
    throw new InvalidOperationException("Security__CookieKeyRing 未配置。Production 使用临时数据保护密钥会让每次重启全员登出，并使已登录会话立即失效。");
builder.Services.AddAuthorization(options =>
{
    // Readiness probes open a connection, query migrations and write a probe file, so they stay loopback-only.
    options.AddPolicy("LocalOnly", policy => policy.RequireAssertion(context =>
        context.Resource is HttpContext http && http.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip)));
});
builder.Services.AddAntiforgery();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.Services.AddHostedService(sp=>sp.GetRequiredService<ApplicationMaintenance>());
await using var app = builder.Build();
var db = app.Services.GetRequiredService<Database>();
if (args.Contains("--check-schema")) { await db.CheckSchemaAsync(); Console.WriteLine("Database schema is compatible."); return; }
if (args.Contains("--migrate")) { await db.MigrateAsync(); Console.WriteLine("Migrations applied."); return; }
if (args.Contains("--bootstrap"))
{
    await db.MigrateAsync();
    await db.BootstrapAsync(Environment.GetEnvironmentVariable("MONOFLOW_ADMIN_LOGIN") ?? "admin", "管理员", Environment.GetEnvironmentVariable("MONOFLOW_ADMIN_PASSWORD") ?? "");
    Console.WriteLine("Initial administrator created with the system and business-data roles."); return;
}
if (args.Contains("--backup"))
{
    var path = backupDirectory;
    Console.WriteLine(await new BackupService(db,fileStorage).CreateExclusiveAsync(path,connection)); return;
}
if (args.Contains("--verify-restore"))
{
    var path = builder.Configuration["Backup:Bundle"] ?? throw new InvalidOperationException("Set Backup__Bundle");
    Console.WriteLine(await new BackupService(db,fileStorage).RestoreIsolatedAsync(path,connection)); return;
}
if(args.Contains("--clean-files")){Console.WriteLine("Files removed: "+await new FileCleanupService(db).CleanUnreferencedAsync());return;}
// Only the server takes the single-instance lock: --migrate, --bootstrap, --backup and the one-shot modes above run
// beside a live application on purpose, and the deploy script depends on that.
await using var instanceLock = await db.OpenInstanceLockAsync();
// Ordinary startup supports stopped-service app replacement. Recovery must validate the restored schema unchanged.
if(recoveryState is null)
{
    app.Logger.LogInformation("Applying pending database migrations before startup.");
    await db.MigrateAsync();
}
await db.CheckSchemaAsync();
resourcePolicy=await db.RunAsync(async workspace=>await workspace.InstallationCompanyAsync() is Guid company
 ?await DocumentResourceSettingsService.ReadAsync(workspace,company,resourceHardware):DocumentResourcePolicy.Recommend(resourceHardware));
app.Logger.LogInformation("Document resources: {Cores} logical CPUs, {MemoryGiB:F1} GiB available to runtime, limits {Resources}",resourceHardware.CpuCores,resourceHardware.MemoryGiB,resourcePolicy.Effective(resourceHardware));
var maintenance=app.Services.GetRequiredService<ApplicationMaintenance>();
app.Use(maintenance.InvokeAsync);
app.UseForwardedHeaders();
app.Use(async(context,next)=>
{
    if(!instanceLock.IsHeld){context.Response.StatusCode=StatusCodes.Status503ServiceUnavailable;return;}
    await next(context);
});
if (!app.Environment.IsDevelopment()) { app.UseExceptionHandler("/error"); app.UseHsts(); app.UseHttpsRedirection(); }
app.UseStaticFiles(); app.UseRouting(); app.UseAuthentication(); app.UseAuthorization(); app.UseRateLimiter(); app.UseAntiforgery();
app.MapSessions();
app.MapAgentAccess();
app.MapGet("/media/products/{id:guid}", async (Guid id, HttpContext context, Database database) =>
{
    var userId = Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    try
    {
        var opened=await FileResponse.OpenAsync(database,context,unit=>new WorkspaceService(new FixedUser(userId),unit).ImageAsync(id),value=>value.FileKey);var image=opened.Metadata;
        var stream = opened.Content;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.Stream(stream,image.ContentType);
    }
    catch (MonoFlow.Domain.RuleViolation) { return Results.NotFound(); }
}).RequireAuthorization();
app.MapGet("/files/contracts/{id:guid}",async(Guid id,HttpContext context,Database database)=>
{
    try
    {
        var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var opened=await FileResponse.OpenAsync(database,context,unit=>new ContractService(new FixedUser(user),unit).DownloadAsync(id,false),value=>value.FileId);var file=opened.Metadata;
        context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Content-Type-Options"]="nosniff";
        return Results.Stream(opened.Content,file.ContentType,file.Name);
    }
    catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
app.MapGet("/files/knowledge/{id:guid}",async(Guid id,HttpContext context,Database database)=>
{
 try{var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);var opened=await FileResponse.OpenAsync(database,context,unit=>new KnowledgeService(new FixedUser(user),unit).VersionAsync(id),value=>value.FileId);var file=opened.Metadata;
        if(await FileResponse.PreviewAsync(context,opened.Content,file.FileId,file.Name) is {} previewResult)return previewResult;var inline=context.Request.Query["preview"]=="true";if(inline&&KnowledgeUi.PreviewKind(file.Name) is not("image" or "pdf"))return Results.NotFound();context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Content-Type-Options"]="nosniff";context.Response.Headers["Content-Security-Policy"]="sandbox; default-src 'none'";return Results.Stream(opened.Content,file.ContentType,inline?null:file.Name);}catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
app.MapGet("/files/attachments/{id:guid}/{mode}",async(Guid id,string mode,HttpContext context,Database database)=>
{
    if(mode is not ("download" or "preview"))return Results.NotFound();
    try
    {
        var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var opened=await FileResponse.OpenAsync(database,context,unit=>new AttachmentService(new FixedUser(user),unit).DownloadAsync(id,false),value=>value.FileId);var file=opened.Metadata;
        if(mode=="preview"&&!file.Previewable)return Results.NotFound();
        if(await FileResponse.PreviewAsync(context,opened.Content,file.FileId,file.Name) is {} previewResult)return previewResult;
        context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Content-Type-Options"]="nosniff";
        context.Response.Headers["Content-Security-Policy"]="sandbox; default-src 'none'; frame-ancestors 'self'";
        context.Response.Headers["Referrer-Policy"]="no-referrer";
        return Results.Stream(opened.Content,file.ContentType,mode=="download"?file.Name:null);
    }
    catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
app.MapGet("/files/templates/{revisionId:guid}",async(Guid revisionId,HttpContext context,Database database,ITemplateInspector inspector,ITemplateAnalyzer analyzer)=>
{
    try
    {
        var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var opened=await FileResponse.OpenAsync(database,context,unit=>new TemplateService(new FixedUser(user),unit,inspector,analyzer).DownloadAsync(revisionId,false),value=>value.FileId);var file=opened.Metadata;
        if(await FileResponse.PreviewAsync(context,opened.Content,file.FileId,file.Filename) is {} previewResult)return previewResult;
        context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Content-Type-Options"]="nosniff";
        return Results.Stream(opened.Content,file.ContentType,file.Filename);
    }
    catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
app.MapGet("/files/template-trials/{artifactId:guid}",async(Guid artifactId,HttpContext context,Database database,IOfficeTemplateRenderer renderer)=>
{
    try
    {
        var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var opened=await FileResponse.OpenAsync(database,context,unit=>new TemplateTrialService(new FixedUser(user),unit,renderer).DownloadAsync(artifactId,false),value=>value.FileId);var file=opened.Metadata;
        if(await FileResponse.PreviewAsync(context,opened.Content,file.FileId,file.Filename) is {} previewResult)return previewResult;
        context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Content-Type-Options"]="nosniff";
        return Results.Stream(opened.Content,file.ContentType,file.ContentType=="application/pdf"&&context.Request.Query["preview"]=="true"?null:file.Filename);
    }
    catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
app.MapGet("/files/document-outputs/{outputId:guid}/{format}",async(Guid outputId,string format,HttpContext context,Database database,IOfficeTemplateRenderer renderer)=>
{
    if(format is not ("pdf" or "office"))return Results.NotFound();
    try
    {
        var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);var preview=context.Request.Query["preview"]=="true";
        var opened=await FileResponse.OpenAsync(database,context,unit=>new DocumentPrintService(new FixedUser(user),unit,renderer).DownloadAsync(outputId,format=="pdf",preview,false),value=>value.FileId);var file=opened.Metadata;
        if(await FileResponse.PreviewAsync(context,opened.Content,file.FileId,file.Filename) is {} previewResult)return previewResult;
        context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Content-Type-Options"]="nosniff";
        return Results.Stream(opened.Content,file.ContentType,format=="pdf"&&preview?null:file.Filename);
    }
    catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
// The approved contract body is served from the file id pinned at approval, not from the attachment or the
// output row, so a later upload or regeneration cannot swap what was approved.
app.MapGet("/files/contracts/{id:guid}/approved-body",async(Guid id,HttpContext context,Database database)=>
{
    try
    {
        var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);var preview=context.Request.Query["preview"]=="true";
        int? revision=int.TryParse(context.Request.Query["revision"],out var parsed)?parsed:null;
        var opened=await FileResponse.OpenAsync(database,context,unit=>new ContractService(new FixedUser(user),unit).ApprovedBodyPdfAsync(id,revision),value=>value.FileId);var file=opened.Metadata;
        if(await FileResponse.PreviewAsync(context,opened.Content,file.FileId,file.Name) is {} previewResult)return previewResult;
        context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Content-Type-Options"]="nosniff";
        context.Response.Headers["Content-Security-Policy"]="sandbox; default-src 'none'; frame-ancestors 'self'";
        context.Response.Headers["Referrer-Policy"]="no-referrer";
        return Results.Stream(opened.Content,file.ContentType,preview?null:file.Name);
    }
    catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
// Artifact markup is model-authored: it is never delivered without a sandboxed, script-free response.
app.MapGet("/files/agent-artifacts/{artifactId:guid}/{format}",async(Guid artifactId,string format,HttpContext context,Database database,IArtifactRenderer renderer)=>
{
    if(!MonoFlow.Domain.ArtifactFormats.Declared.Contains(format))return Results.NotFound();
    try
    {
        var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);var preview=context.Request.Query["preview"]=="true";
        var opened=await FileResponse.OpenAsync(database,context,unit=>new AgentArtifactService(new FixedUser(user),unit,renderer).DownloadAsync(artifactId,format,false),value=>value.FileId);var file=opened.Metadata;
        context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Content-Type-Options"]="nosniff";
        context.Response.Headers["Content-Security-Policy"]="sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src 'none'; form-action 'none'; frame-ancestors 'none'";
        return Results.Stream(opened.Content,file.ContentType,preview?null:file.Filename);
    }
    catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
app.MapGet("/files/conversation/{id:guid}",async(Guid id,HttpContext context,Database database)=>
{
 try{var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);var opened=await FileResponse.OpenAsync(database,context,unit=>new ConversationAttachmentService(new FixedUser(user),unit).DownloadAsync(id,false),value=>value.FileId);var file=opened.Metadata;
        if(await FileResponse.PreviewAsync(context,opened.Content,file.FileId,file.Name) is {} previewResult)return previewResult;context.Response.Headers.CacheControl="no-store";context.Response.Headers["X-Content-Type-Options"]="nosniff";context.Response.Headers["Content-Security-Policy"]="sandbox; default-src 'none'";return Results.Stream(opened.Content,file.ContentType,file.Name);}catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
app.MapGet("/files/conversation/{id:guid}/inline",async(Guid id,HttpContext context,Database database)=>
{
 try{
  var user=Guid.Parse(context.User.FindFirstValue(ClaimTypes.NameIdentifier)!);var opened=await FileResponse.OpenAsync(database,context,unit=>new ConversationAttachmentService(new FixedUser(user),unit).DownloadAsync(id,false),value=>value.FileId);var file=opened.Metadata;
  if(!MonoFlow.Domain.ImageContent.IsInline(file.ContentType))return Results.NotFound();
  context.Response.Headers.CacheControl="private,max-age=300";context.Response.Headers["X-Content-Type-Options"]="nosniff";
  context.Response.Headers["Content-Security-Policy"]="sandbox; default-src 'none'";context.Response.Headers.ContentDisposition="inline";
  return Results.Stream(opened.Content,file.ContentType);
 }catch(MonoFlow.Domain.RuleViolation){return Results.NotFound();}
}).RequireAuthorization();
// Language selection is now available directly in the account menu.
app.MapGet("/system/language", () => Results.Redirect("/"));
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" })).RequireAuthorization("LocalOnly");
app.MapHealthChecks("/health/ready").RequireAuthorization("LocalOnly");
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
using var instanceMonitorStop=CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
var instanceMonitor=instanceLock.MonitorAsync(()=>
{
    if(maintenance.Active)return;
    app.Logger.LogCritical("Application instance lock lost; refusing new work and stopping the server.");
    Environment.ExitCode=1; // systemd Restart=on-failure starts a fresh process that must acquire the lock again.
    app.Lifetime.StopApplication();
},instanceMonitorStop.Token);
try{await app.RunAsync();}
finally{instanceMonitorStop.Cancel();await instanceMonitor;}

}
catch(Exception error)when(RecoveryStateStore.ReadMaintenance(maintenancePath) is not null)
{
    Console.Error.WriteLine("Recovery startup failed ("+error.GetType().Name+"); keeping maintenance available.");
    await ApplicationMaintenance.RunMaintenanceOnlyAsync(args,maintenancePath);
}
