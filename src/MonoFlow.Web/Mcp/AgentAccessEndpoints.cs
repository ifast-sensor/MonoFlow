using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

internal sealed class PersonalBearer(IOptionsMonitor<AuthenticationSchemeOptions> options,ILoggerFactory logger,
    UrlEncoder encoder,IUnitOfWork database):AuthenticationHandler<AuthenticationSchemeOptions>(options,logger,encoder)
{
    internal const string Method="PersonalApiToken";
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header=Request.Headers.Authorization.ToString();
        if(!header.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase))return AuthenticateResult.NoResult();
        var secret=header[7..];
        if(secret.Length!=67||!secret.StartsWith("mf_",StringComparison.Ordinal))return AuthenticateResult.Fail("无效 Token");
        var identity=await database.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
        if(identity is null)return AuthenticateResult.Fail("无效或已撤销的 Token");
        var claims=new ClaimsIdentity([new(ClaimTypes.NameIdentifier,identity.UserId.ToString()),new("token",identity.Id.ToString()),
            new("company",identity.CompanyId.ToString()),new(ClaimTypes.Name,identity.Name)],Method);
        return AuthenticateResult.Success(new(new ClaimsPrincipal(claims),Method));
    }
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate="Bearer";
        Response.StatusCode=401;
        return Task.CompletedTask;
    }
}

public static class AgentAccessEndpoints
{
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public static void AddAgentAccess(this IServiceCollection services)
    {
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions,PersonalBearer>(PersonalBearer.Method,_=>{});
        services.AddMcpServer().WithHttpTransport(o=>o.Stateless=true)
            .WithListToolsHandler(async(ctx,ct)=>
            {
                var tools=await Business(ctx.User,ctx.Services!).ListAsync();
                return new ListToolsResult{Tools=tools.Select(t=>new Tool{Name=t.Name,Description=t.Description,InputSchema=t.Schema,
                    Annotations=new ToolAnnotations{ReadOnlyHint=t.ReadOnly,DestructiveHint=t.MayChangeExisting,IdempotentHint=true,OpenWorldHint=false}}).ToList()};
            })
            .WithCallToolHandler(async(ctx,ct)=>
            {
                var request=ctx.Params!;
                try
                {
                    var args=JsonSerializer.SerializeToElement(request.Arguments??new Dictionary<string,JsonElement>(),Json);
                    return Result(await Business(ctx.User,ctx.Services!,ct).CallAsync(request.Name,args));
                }
                catch(RuleViolation ex){return Result(new{code=ex.Code,reason=ex.Message,context=ex.Data["businessContext"]},true);}
                catch(JsonException ex){return Result(new{code="invalid_arguments",path=ex.Path,reason="字段缺少、类型或格式不符合工具定义。"},true);}
            });
    }
    static CallToolResult Result(object value,bool error=false)
    {
        var data=JsonSerializer.SerializeToElement(value,Json);
        return new(){Content=[new TextContentBlock{Text=data.GetRawText()}],StructuredContent=data.ValueKind==JsonValueKind.Object?data:null,IsError=error};
    }
    static AgentAccessBusiness Business(ClaimsPrincipal? principal,IServiceProvider services,CancellationToken tokenCancellation=default)
    {
        var identity=principal?.Identities.SingleOrDefault(i=>i.AuthenticationType==PersonalBearer.Method)??throw SessionErrors.Required();
        var token=new PersonalTokenIdentity(Guid.Parse(identity.FindFirst("token")!.Value),Guid.Parse(identity.FindFirst(ClaimTypes.NameIdentifier)!.Value),
            Guid.Parse(identity.FindFirst("company")!.Value),identity.Name!);
        return new(new(token),services.GetRequiredService<IUnitOfWork>(),services.GetService<ISystemRuntimeProbe>(),services.GetService<IKnowledgeEmbedding>(),services.GetService<IOfficeTemplateRenderer>(),services.GetService<IDocumentPdfRenderer>(),services.GetService<ITemplateInspector>(),tokenCancellation);
    }
    public static void MapAgentAccess(this WebApplication app)
    {
        var auth=new AuthorizeAttribute{AuthenticationSchemes=PersonalBearer.Method};
        app.MapMcp("/mcp").RequireAuthorization(auth);
        app.MapGet("/mcp/outputs/{id:guid}",async(HttpContext http,Guid id,bool? pdf)=>
        {
            try
            {
                var file=await Business(http.User,http.RequestServices).DownloadOutputAsync(id,pdf==true);
                return Results.File(file.Data,file.ContentType,file.Filename);
            }
            catch(RuleViolation){return Results.NotFound();}
        }).RequireAuthorization(auth);
        app.MapGet("/mcp/attachments/{id:guid}",async(HttpContext http,Guid id)=>
        {
            try
            {
                var file=await Business(http.User,http.RequestServices).DownloadAttachmentAsync(id);
                return Results.File(file.Data,file.ContentType,file.Name);
            }
            catch(RuleViolation){return Results.NotFound();}
        }).RequireAuthorization(auth);
        app.MapPost("/mcp/files",async(HttpContext http,string name,IImageOptimizer images)=>
        {
            var api=Business(http.User,http.RequestServices);
            try
            {
                if(!await api.CanStageAsync())return Results.StatusCode(403);
                if(http.Request.ContentLength>AttachmentService.MaximumBytes)return Results.StatusCode(413);
                if(http.Features.Get<IHttpMaxRequestBodySizeFeature>() is {IsReadOnly:false} size)size.MaxRequestBodySize=AttachmentService.MaximumBytes;
                var file=await AttachmentService.ReadUploadAsync(name,http.Request.Body,images,http.RequestAborted);
                return Results.Ok(new{fileId=await api.StageAsync(file),file.Name,file.Size,file.Sha256});
            }
            catch(RuleViolation ex){return Results.Json(new{code=ex.Code,reason=ex.Message},statusCode:ex.Code=="access_denied"?403:400);}
        }).RequireAuthorization(auth);
    }
}
