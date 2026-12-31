using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed record AccessTool(string Name,string Description,JsonElement Schema,bool ReadOnly,bool MayChangeExisting);
public sealed class AgentAccessBusiness(PersonalTokenUser user,IUnitOfWork database,ISystemRuntimeProbe? probe=null,IKnowledgeEmbedding? embedding=null,IOfficeTemplateRenderer? office=null,IDocumentPdfRenderer? pdf=null,ITemplateInspector? inspector=null,CancellationToken cancellation=default)
{
    CancellationToken requestCancellation=>cancellation;
    Func<IWorkspace,Actor,Guid,bool,Task> JobReceipt(string tool,Guid key,JsonElement raw)
    {
        if(key==Guid.Empty)throw new RuleViolation("请提供有效的 requestId。","invalid_arguments");
        var hash=BusinessExecutor.Fingerprint(new{tool,args=Canonical(raw)});
        var action="mcp."+userToken.ToString("N");
        return async(db,a,id,replayed)=>{
            if(await db.SalesResultAsync(a.Id,action,key,hash) is Guid previous)
            {
                if(!replayed || previous!=id)throw new RuleViolation("此 requestId 已用于其他输出，请新建请求。");
                return;
            }
            await db.RecordSalesResultAsync(a.Id,action,key,hash,id);
            await db.NoteTokenWriteAsync(a,user.Identity,tool,id);
        };
    }
    async Task<object> ReadTrial(TrialRead q)
    {
        var (trial,file)=await run.Read(async(db,a)=>{
            a.Require("template.manage");
            var trial=(await db.TemplateTrialsAsync(a.CompanyId,q.TemplateId)).SingleOrDefault(t=>t.Artifacts.Any(f=>f.Id==q.ArtifactId))??throw new RuleViolation("样张不属于当前模板。");
            var file=await db.TemplateTrialFileAsync(a.CompanyId,q.ArtifactId)??throw new RuleViolation("样张不存在。");
            return(trial,file);
        });
        return new{q.TemplateId,q.ArtifactId,trialId=trial.Id,trial.RevisionId,trial.MappingId,structure=inspector!.Inspect(file.Filename,file.Data)};
    }
    async Task<Guid> SaveTemplate(IWorkspace db,Actor actor,TemplateFileInput input,Guid key)
    {
        actor.Require("template.manage");
        _=TemplateFields.For(input.Kind);
        var name=Rules.Required(input.Name,"模板名称",80);
        if(input.TemplateId==Guid.Empty || input.Version<0)throw new RuleViolation("模板标识或版本无效。");
        var file=await db.ConsumeUploadAsync(actor,input.FileId);
        if(file.Data.Length>TemplateService.MaximumBytes)throw new RuleViolation("模板文件不能超过 20 MB。");
        var structure=inspector!.Inspect(file.Name,file.Data);
        return await TemplateService.SaveUpload(db,actor,new(input.TemplateId,input.Version,key,input.Kind,name),file.Name,file.Data,structure,file.Sha256);
    }
    public Task<TemplateFile> DownloadOutputAsync(Guid id,bool pdf)=>(printing??throw new RuleViolation("未配置打印服务。")).DownloadAsync(id,pdf);
    Guid userToken=>user.Identity.Id;
    readonly BusinessExecutor run=new(user,database);
    readonly WorkspaceService workspace=new(user,database);
    readonly SalesService sales=new(user,database);
    readonly TemplateTrialService? trials=office is null?null:new(user,database,office);
    readonly DocumentPrintService? printing=office is null?null:new(user,database,office,pdf);
    readonly ContractService contracts=new(user,database);
    readonly ShipmentService shipments=new(user,database);
    readonly DocumentCorrectionService corrections=new(user,database);
    readonly LoanService loans=new(user,database);
    readonly DocumentFlowService flows=new(user,database);
    static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,RespectNullableAnnotations=true,RespectRequiredConstructorParameters=true};
    sealed record Entry(AccessTool Tool,Func<Actor,bool> Visible,Func<AgentAccessBusiness,JsonElement,Task<object>> Call);
    static readonly IReadOnlyDictionary<string,Entry> Tools=BuildCatalogue();
    internal static IReadOnlyList<AccessTool> RegisteredTools => Tools.Values.Select(e=>e.Tool).ToArray();
    bool Available(Entry tool,Actor actor)=>tool.Visible(actor) && (tool.Tool.Name switch{
        "generate_document_output" or "generate_template_trials"=>printing is not null,
        "read_template_trial" or "save_print_template"=>inspector is not null,
        _=>true
    });
    public async Task<AccessTool[]> ListAsync()
    {
        var actor=await workspace.MeAsync();
        return Tools.Values.Where(t=>Available(t,actor)).Select(t=>t.Tool).ToArray();
    }
    public async Task<object> CallAsync(string name,JsonElement args)
    {
        var actor=await workspace.MeAsync();
        if(args.ValueKind!=JsonValueKind.Object)throw new RuleViolation("工具参数必须是对象。","invalid_arguments");
        if(!Tools.TryGetValue(name,out var tool)||!Available(tool,actor))throw new RuleViolation("工具不可用或没有权限。","access_denied");
        try { return await tool.Call(this,args); }
        catch(ToolArgumentsException e) { throw new RuleViolation($"{e.Path}：{e.Expected}。","invalid_arguments"); }
    }
    static bool CanStage(Actor a)=>a.Has("template.manage") || ContractService.ArchivePermissions.All(a.Has) || a.Has("knowledge.view") && a.Has("knowledge.write")
        || new[]{"order","quotation","contract","shipment"}.Any(kind=>a.Has(kind+".view") && a.Has(kind+".attachment.upload"));
    public async Task<bool> CanStageAsync()=>CanStage(await workspace.MeAsync());
    public Task<Guid> StageAsync(DocumentAttachment file)=>run.Write((db,a)=>
    {
        if(!CanStage(a))throw new RuleViolation("没有上传资料的权限。","access_denied");
        return db.StageUploadAsync(a,file);
    });
    public Task<DocumentAttachment> DownloadAttachmentAsync(Guid id)=>run.Read((db,a)=>AttachmentService.DownloadWithinAsync(db,a,id,true));
    record IdInput(Guid Id);
    record Save<T>(Guid RequestId,T Input);
    record ReplaceEvidence(Guid AttachmentId,long Version,string Reason,Guid? ReplacementId=null,Guid? UploadFileId=null);
    record CleanEvidence(AttachmentTarget Target,Guid AttachmentId,long Version,string Reason);
    record SkuChange(Guid ProductId,long Version,List<ProductSpecification> Specifications);
    record Prices(Guid ProductId,long Version,SpecificationPriceChange Change);
    record Archive(ContractArchiveInput Contract,Guid FileId);
    record Conversion(Guid Id,long Version,DateOnly OrderDate,DateOnly? DeliveryDate=null);
    record Remove(Guid Id,long Version,string Action,string? Reason=null);
    record ActionInput(Guid Id,long Version,string Transition,string Note="",DateOnly? Date=null,Guid? FileId=null,bool Checked=false,Dictionary<Guid,decimal>? Quantities=null,long? FlowVersion=null,Guid? DefinitionId=null);
    record Materials(Guid Id,string Transition);
    record NoInput;
    record Parameters(Guid ProductId,long Version,List<ParameterValue> Values);
    record SkuRemoval(Guid ProductId,long Version,Guid SpecificationId,long SpecificationVersion);
    record AliasInput(Guid? ProductId,string Term,string Source);
    record AliasReview(Guid SubmissionId,long Version,Guid? ProductId,bool Approve,string Reason,bool AcknowledgeAmbiguity=false);
    record AliasDisable(Guid ProductId,long Version,string Term,string Reason);
    record KnowledgeLookup(string Query,Guid? ProductId=null);
    record KnowledgeMaintenance(Guid Id,long Version,string Action,string Reason="");
    record HelpTopic(string Topic="overview");
    record PrintJob(PrintTarget Target,long Version,Guid PublicationId,bool Pdf=false);
    record TrialJob(Guid TemplateId,long Version);
    record TrialRead(Guid TemplateId,Guid ArtifactId);
    record TemplateFileInput(Guid FileId,Guid TemplateId,long Version,string Kind,string Name);
    record TemplateCommand(Guid TemplateId,long Version,string Action,Guid? TrialId=null,string Language="",long DefaultRevision=0,bool LayoutChecked=false,bool FieldsChecked=false,bool SamplesCleared=false);
    record PatchInput(Guid TemplateId,TemplatePatch Patch);
    record FileRename(Guid VersionId,long DocumentVersion,string Name);
    record PrintOptions(PrintTarget Target,string Language="zh-CN",int OutputPage=1);
    record TemplateLookup(string Kind,string Search="",int Page=1);
    record ProductPicture(Guid ProductId,Guid ImageId,long Version,string Action,string Caption="",int SortOrder=0);
    record KnowledgeFile(Guid FileId,Guid DocumentId,long Version,string Title,Guid? ProductId=null,string Visibility="private");
    record DocumentFile(Guid FileId,Guid Id,long Version,string Category,string Description,bool ContainsPrices,bool ContentChecked,Guid? VersionId=null);
    record DeleteAttachment(Guid AttachmentId,long Version,string Reason);
    record CopyDocument(Guid Id,long Version);
    record SaveCorrection(
        [property: System.ComponentModel.Description("本次保存的唯一标识，重试时沿用。")] Guid RequestId,
        [property: System.ComponentModel.Description("已核对的原预览入参。")] DocumentCorrectionInput Input,
        [property: System.ComponentModel.Description("该次预览返回的校验值。")] string PreviewHash);
    record CorrectionSubmit(Guid DocumentId,long Revision);
    record FinishDelivery(Guid OrderId,Guid Id,long Version,string Note);
    static T Parse<T>(JsonElement raw)=>raw.Deserialize<T>(Json)??throw new JsonException("需要有效的工具参数。");

    static IReadOnlyDictionary<string,Entry> BuildCatalogue()
    {
        var result=new Dictionary<string,Entry>(StringComparer.Ordinal);
        void Register<T>(string name,string description,string permissions,bool readOnly,bool mayChangeExisting,Func<AgentAccessBusiness,JsonElement,Task<object>> call,bool serverKey=false,Func<Actor,bool>? visible=null)
        {
            var grants=permissions.Split(' ',StringSplitOptions.RemoveEmptyEntries).Select(group=>group.Split('|')).ToArray();
            var schema=AIJsonUtilities.CreateJsonSchema(typeof(T),serializerOptions:Json);
            if(serverKey)
            {
                var node=JsonNode.Parse(schema.GetRawText())!;
                var input=node["properties"]!["input"]!;
                input["properties"]!.AsObject().Remove("key");
                if(input["required"] is JsonArray required)
                    required.Remove(required.Single(field=>field!.GetValue<string>()=="key"));
                schema=JsonSerializer.SerializeToElement(node);
            }
            var spec=new AccessTool(name,description,schema,readOnly,mayChangeExisting);
            result.Add(name,new(spec,visible??(a=>grants.All(group=>group.Any(a.Has))),call));
        }
        void Read<T>(string name,string description,string permissions,Func<AgentAccessBusiness,T,Task<object>> read)=>
            Register<T>(name,description,permissions,readOnly:true,mayChangeExisting:false,(api,raw)=>read(api,Parse<T>(raw)));
        const string fileInput="客户端用本连接的 Bearer 向 MCP 地址后的 /files?name=文件名 POST 文件原始字节，文件名须 URL 编码。后续操作填返回的 fileId。";
        const string writeAdvice="调用成功就会保存。先告诉用户准备新增或修改什么，以及对其他单据的已知影响。用户已同意就直接做，需求不清楚或发现额外影响时再问。";
        const string retryAdvice="每次操作用新的 UUID 作 requestId，重试同一次操作时用原值。";
        void Write<T>(string name,string kind,string description,string permissions,Func<IWorkspace,Actor,T,Guid,Task<Guid>> save,bool removal=false,bool additiveOnly=false,bool serverKey=false)=>
            BindWrite<T>(name,kind,description,permissions,(_,db,a,i,k)=>save(db,a,i,k),removal,additiveOnly,serverKey);
        void BindWrite<T>(string name,string kind,string description,string permissions,Func<AgentAccessBusiness,IWorkspace,Actor,T,Guid,Task<Guid>> save,bool removal=false,bool additiveOnly=false,bool serverKey=false)=>
            Register<Save<T>>(name,description+"。"+(removal?"调用成功就会按检查结果执行。":writeAdvice)+retryAdvice,permissions,readOnly:false,mayChangeExisting:!additiveOnly,async(api,raw)=>
            {
                var arguments=raw;
                if(serverKey)
                {
                    var node=JsonNode.Parse(raw.GetRawText()) as JsonObject;
                    if(node?["input"] is not JsonObject input || !Guid.TryParse(node["requestId"]?.ToString(),out var requestId)
                        || input.Any(p=>p.Key.Equals("key",StringComparison.OrdinalIgnoreCase)))
                        throw new RuleViolation("请提供 requestId 和 input，业务操作键由系统生成。","invalid_arguments");
                    input["key"]=DocumentFlowService.StableId($"{api.userToken:N}/{requestId:N}");
                    arguments=JsonSerializer.SerializeToElement(node);
                }
                var cmd=Parse<Save<T>>(arguments);
                if(cmd.Input is null||cmd.RequestId==Guid.Empty)throw new RuleViolation("请提供 requestId 和 input。","invalid_arguments");
                if(cmd.Input is CommercialDraft {Version:0} draft && !raw.EnumerateObject().First(p=>p.Name.Equals("input",StringComparison.OrdinalIgnoreCase)).Value.EnumerateObject().Any(p=>p.Name.Equals("PriceBasis",StringComparison.OrdinalIgnoreCase)))
                    draft.PriceBasis=PricingCalculator.Inclusive;
                return await api.ExecuteAsync(name,kind,cmd.RequestId,raw,(db,a)=>save(api,db,a,cmd.Input,DocumentFlowService.StableId($"{api.userToken:N}/{cmd.RequestId:N}")),removal);
            },serverKey);

        void Command<T>(BusinessAgentCommand<T> command)=>
            Write<T>(command.Name,command.ResultKind,command.Description,command.Permissions,
                (db,a,input,key)=>command.Execute(db,a,input),serverKey:true);

        void SharedRead(AgentTool spec,string permission,Func<AgentAccessBusiness,JsonElement,Task<object>> read)
        {
            result.Add(spec.Name,new(new(spec.Name,spec.Description,spec.Schema,true,false),a=>a.Has(permission),read));
        }
        foreach(var binding in BusinessAgentReads.ByName.Values)
        {
            var tool=binding.Tool;
            bool Visible(Actor a)=>binding.Visible(a) && !(a.IsCustomer && AgentService.Policy(tool.Name).InternalAudience);
            result.Add(tool.Name,new(new(tool.Name,tool.Description,tool.Schema,true,false),Visible,(api,raw)=>api.run.Read<object>(async(db,a)=>
            {
                if(!Visible(a))throw new RuleViolation("没有读取权限。","access_denied");
                AgentService.ValidateKnownInputs(tool.Schema,raw);
                var (text,_)=await binding.Read(db,a,[a],raw,new());
                using var doc=JsonDocument.Parse(text);
                return doc.RootElement.Clone();
            })));
        }
        SharedRead(BusinessAgentQueries.Customers with{Name="find_customers"},"customer.view",(api,raw)=>api.run.Read<object>(async(db,a)=>
            (await BusinessAgentQueries.SearchCustomers(db,a,[a],Parse<BusinessAgentQueries.CustomerSearch>(raw),null,false)).Result));
        SharedRead(BusinessAgentQueries.Skus,"product.view",(api,raw)=>api.run.Read<object>(async(db,a)=>
            (await BusinessAgentQueries.SearchSkus(db,a,[a],Parse<BusinessAgentQueries.SkuSearch>(raw),null)).Result));
        Read<CustomerQuery>("search_customers","分页浏览客户，可按状态、类型或客户关系筛选","customer.view",async(s,q)=>await s.workspace.CustomerPageAsync(q));
        Read<IdInput>("get_customer","读取客户、联系方式和收货地址","customer.view",async(s,q)=>await s.workspace.CustomerAsync(q.Id));
        Read<ProductQuery>("search_products","查询产品编号、型号、名称和单位","product.view",async(s,q)=>{
            var p=await s.workspace.ProductPageAsync(q);
            return new{p.Page,p.PageSize,p.Total,items=p.Items.Select(x=>new{x.Id,x.Code,x.Name,x.Kind,x.Unit,x.Version})};
        });
        Read<IdInput>("get_product","读取型号和销售规格，价格按账号权限返回","product.view",async(s,q)=>new{product=await s.workspace.ProductAsync(q.Id),skus=await s.workspace.SpecificationsAsync(q.Id)});
        Read<SalesSkuQuery>("search_skus","分页查找销售规格、规格版本与有权查看的标准价","product.view",async(s,q)=>await s.workspace.SalesSkuPageAsync(q));
        Read<LoanQuery>("search_loans","查找租借发货来源","loan.view",async(s,q)=>await s.loans.PageAsync(q));
        Read<IdInput>("get_loan","读取租借台账和来源行","loan.view",async(s,q)=>await s.loans.GetAsync(q.Id));
        Read<SalesQuery>("search_quotations","查询报价单","quotation.view",async(s,q)=>await s.sales.PageAsync(q));
        Read<SalesQuery>("search_orders","查询订单及交付状态","order.view",async(s,q)=>await s.sales.PageAsync(q,true));
        Read<BusinessListQuery>("search_contracts","按客户、编号、合同类型或原件摘要查找合同","contract.view",async(s,q)=>await s.contracts.PageAsync(q));
        Read<ShipmentQuery>("search_shipments","按来源、客户和状态查询发货单","shipment.view",async(s,q)=>await s.shipments.PageAsync(q));
        Read<IdInput>("get_quotation","读取报价单、明细及版本","quotation.view",async(s,q)=>await s.sales.QuoteAsync(q.Id));
        Read<IdInput>("get_order","读取订单、明细及版本","order.view",async(s,q)=>await s.sales.OrderAsync(q.Id));
        Read<IdInput>("get_quotation_draft","取出整张报价单，改好后用 save_quotation 保存","quotation.view quotation.write quotation.amount.read",async(s,q)=>await s.sales.EditableDraftAsync(q.Id,false));
        Read<IdInput>("get_order_draft","取出整张订单供修改，保留原来的计价方式和明细行 ID","order.view order.write order.amount.read",async(s,q)=>await s.sales.EditableDraftAsync(q.Id,true));
        Read<IdInput>("get_contract","读取合同及当前版本","contract.view",async(s,q)=>await s.contracts.GetAsync(q.Id));
        Read<IdInput>("get_shipment","读取发货单及来源明细","shipment.view",async(s,q)=>await s.shipments.GetAsync(q.Id));
        Read<IdInput>("get_contract_draft","取出整份合同供修改，保留明细、付款节点和版本。","contract.view contract.write contract.amount.read",async(s,q)=>await s.contracts.EditableDraftAsync(q.Id));
        Read<IdInput>("get_shipment_draft","取出整张发货单供修改，保留来源明细和版本","shipment.view shipment.write",async(s,q)=>await s.shipments.EditableDraftAsync(q.Id));
        Read<NoInput>("list_signing_parties","选择合同签约主体","contract.write contract.amount.read",async(s,_)=>await s.parties.ListAsync());
        static bool CanCorrect(Actor a)=>new[]{"order","contract","shipment","loan"}.Any(kind=>a.Has(kind+".view")&&a.Has(DocumentCorrectionService.Permission(kind)));
        Register<DocumentCorrectionReference>("get_document_correction","读取待纠正单据的版本、明细和原值。合同另返回对方联系人、可选负责人和签约主体。","",true,false,async(s,raw)=>{
            var q=Parse<DocumentCorrectionReference>(raw);
            var document=await s.corrections.GetAsync(q.Kind,q.Id);
            return new{document,contractOptions=document.ContractOptions};
        },visible:CanCorrect);
        Register<DocumentCorrectionInput>("preview_document_correction","预览单据录入纠正及关联影响，返回差异和 previewHash。支持补改已归档合同的对方联系人、电话和邮箱。","",true,false,async(s,raw)=>{
            var input=Parse<DocumentCorrectionInput>(raw);
            var preview=await s.corrections.PreviewAsync(input);
            return new{preview,previewHash=DocumentCorrectionService.PreviewHash(input,preview)};
        },visible:CanCorrect);
        Register<SaveCorrection>("save_document_correction","保存用户已核对的录入纠正。版本或差异变化时须重新预览。","",false,true,async(s,raw)=>{
            var q=Parse<SaveCorrection>(raw);
            if(q.RequestId==Guid.Empty)throw new RuleViolation("请提供有效的 requestId。","invalid_arguments");
            return await s.ExecuteAsync("save_document_correction","operation",q.RequestId,raw,
                (db,a)=>DocumentCorrectionService.SaveReviewedAsync(db,a,q.Input,q.PreviewHash),false,
                (db,a)=>DocumentCorrectionService.LoadAsync(db,a,q.Input.Kind,q.Input.Id,true));
        },visible:CanCorrect);
        Read<OrderDraft>("preview_order_adjustment",BusinessAgentQueries.OrderAdjustment+"预览返回受影响的单据和保存所需的 adjustmentContextHash","order.view order.write order.amount.read",async(s,q)=>await s.sales.PreviewOrderAdjustmentAsync(q));

        Write<SalesCustomerCreate>("create_customer","customer","新建客户，自动编号时 code 填空字符串","customer.view customer.write",(db,a,input,key)=>SalesMasterDataService.SaveCustomerWithinAsync(db,a,new(key,input),key,"customer.quick-create"),additiveOnly:true);
        Read<NoInput>("list_product_categories","读取产品分类以选择 categoryId","product.view",async(s,_)=>await s.workspace.CategoriesAsync());
        Write<SalesProductCreate>("create_product","product","创建型号及默认销售 SKU；指定价格须有价格维护权限","product.view product.write",(db,a,i,k)=>SalesMasterDataService.SaveProductWithinAsync(db,a,new(k,i),k,"product.quick-create"),additiveOnly:true);
        Write<SkuChange>("save_skus","product","新增或修改同型号下可复用的销售 SKU。传 productId、型号 version 和本次涉及的完整规格，每项 productId 均为该型号。新增项 version=0，已有项保留 id 和当前 version。未列出的 SKU 保留。返回型号 id。","product.view product.write",(db,a,i,k)=>WorkspaceService.SaveSpecificationsWithinAsync(db,a,i.ProductId,i.Version,i.Specifications));
        Write<Prices>("save_sku_prices","product","修改 SKU 的阶梯价，说明哪一档数量的单价从多少改到多少。传型号和规格的当前版本","product.view product.price.read product.price.write",(db,a,i,k)=>WorkspaceService.SaveSpecificationPricesWithinAsync(db,a,i.ProductId,i.Version,i.Change));
        Write<Customer>("save_customer","customer","保存完整客户资料，修改前用 get_customer 读取当前版本","customer.view customer.write",(db,a,i,k)=>WorkspaceService.SaveCustomerWithinAsync(db,a,i));
        Write<QuoteDraft>("save_quotation","quotation","新建或修改报价单。默认按含税单价报价，填 grossUnitPrice 和 taxRate。改已有报价时传完整草稿，保留 id 和 version。新建时 ownerId 仅在用户明确指定或附件明确我方负责人时填写，先用 search_people 核对；date 取附件明确单据日期，不默认今天。"+BusinessAgentQueries.LineSpecificationScope,"quotation.view quotation.write quotation.amount.read",SalesService.SaveCommercialWithinAsync);
        Write<OrderDraft>("save_order","order","新建或修改销售订单，默认用含税单价。改已有订单时传完整草稿，保留 id 和 version。新建时 ownerId 仅在用户明确指定或附件明确我方负责人时填写，先用 search_people 核对；date 取附件明确单据日期，不默认今天。改已确认订单的明细时，先用 preview_order_adjustment 看哪些单据会跟着变，告诉用户，保存时带上 adjustmentContextHash。"+BusinessAgentQueries.LineSpecificationScope,"order.view order.write order.amount.read",SalesService.SaveCommercialWithinAsync);
        Write<Conversion>("convert_quotation","order","把客户已接受的报价单转成销售订单，新订单会关联这张报价单并继承其负责人","quotation.view quotation.convert quotation.amount.read order.view order.write order.amount.read",(db,a,i,k)=>SalesService.ConvertWithinAsync(db,a,new(i.Id,i.Version,k,i.OrderDate,i.DeliveryDate)));
        Write<ContractDraft>("save_contract","contract","保存合同。默认保存关联销售订单的合同：已有销售合同用附件工具补原件，已有订单传入 orderId 基于该订单准备，两者都没有先保存订单草稿；独立租赁用 independentRental、customerId 和明细。新建时 ownerId 仅在用户明确指定或附件明确我方负责人时填写，先用 search_people 核对；订单合同未指定时继承订单负责人。date 取附件明确单据日期，不默认今天。只有用户明确要求历史备查、不管理履约时才用 archive_contract；单说旧合同、已签、已发货都不足以触发。","contract.view contract.write contract.amount.read",ContractService.SaveWithinAsync);
        Write<Archive>("archive_contract","contract","历史合同归档。仅在用户明确要求历史备查、不管理履约时使用；单说归档、旧合同、已签、已发货、查不到订单都不足以触发。保存合同原件及资料，不建订单、审批或签署；保存后可按原件补录标的，数量必填、价格可未知，归档金额与付款计划独立。date 必须是原件明确的合同单据日期，缺失或有歧义先询问，只有用户明确要求按今天登记才填今天；ownerId 取原件明确的我方负责人并用 search_people 核对，未指定时使用当前执行人。"+fileInput,"contract.view contract.write contract.archive contract.amount.read contract.attachment.upload contract.attachment.read",
            async(db,a,i,k)=>await ContractService.ArchiveWithinAsync(db,a,i.Contract,await db.ConsumeUploadAsync(a,i.FileId),k,staged:true));
        Write<ShipmentDraft>("save_shipment","shipment","新建或修改发货草稿。订单发货选 order，租借发货选 loan，直接发货选 direct。来源明细和发货明细各用自己的 id。"+BusinessAgentQueries.ShipmentSpecificationScope,"shipment.view shipment.write",ShipmentService.SaveWithinAsync);


        Read<CustomerActivityQuery>("list_customer_activities","查询客户实际沟通记录、联系人和下一步约定","customer.view",async(s,q)=>await s.run.Read((db,a)=>CustomerActivityService.PageWithinAsync(db,[a],q)));
        Read<CustomerFollowUpQuery>("check_customer_follow_up","按最近联系日期或约定跟进日期查询客户","customer.view",async(s,q)=>await s.run.Read((db,a)=>CustomerActivityService.CheckWithinAsync(db,[a],q)));
        Read<ListQuery>("list_knowledge_documents","分页查询当前账号可见的资料","knowledge.view",async(s,q)=>await s.knowledge.PageAsync(q));
        Read<KnowledgeLookup>("search_knowledge","检索可见资料正文，返回段落及引用位置","knowledge.view",async(s,q)=>await s.knowledge.SearchResultAsync(q.Query,q.ProductId));
        Read<IdInput>("get_service_completions","查看订单已登记和已冲正的服务履约记录","order.view",async(s,q)=>await s.completions.HistoryAsync(q.Id));
        Read<AttachmentTarget>("list_document_attachments","查询单据指定版本的附件及当前凭证、替换状态。返回可供读取、替换和清理操作使用的附件 id","quotation.attachment.read|order.attachment.read|contract.attachment.read|shipment.attachment.read",(s,q)=>s.run.Read<object>(async(db,a)=>await AttachmentService.ListWithinAsync(db,a,q)));
        Read<IdInput>("read_document_attachment","读取已获授权的单据附件元数据。用同一 Bearer 从 downloadPath 下载原件","quotation.attachment.read|order.attachment.read|contract.attachment.read|shipment.attachment.read",(s,q)=>s.run.Read<object>(async(db,a)=>{
            var f=await AttachmentService.DownloadWithinAsync(db,a,q.Id);
            return new{f.Id,f.Name,f.Category,f.Description,f.Size,f.ContentType,f.Sha256,f.Evidence,f.ReplacedById,f.ReplacementName,downloadPath=$"mcp/attachments/{f.Id}"};
        }));
        Read<NoInput>("get_backup_status","查看最近备份和隔离恢复验证结果","system.backup",async(s,_)=>await s.system.BackupAsync());
        Read<NoInput>("get_storage_usage","查看实例存储占用和数据采样时间","system.info",async(s,_)=>await s.system.StorageAsync());
        Read<NoInput>("get_system_status","查看系统任务、运行情况和资源采样","system.info",async(s,_)=>await s.system.OverviewAsync());

        Write<CustomerActivityDraft>("save_customer_activity","operation","记录客户沟通，修改时保留记录 ID 和版本","customer.view customer.write",CustomerActivityService.SaveWithinAsync);
        Write<ProductBrand>("save_product_brand","operation","维护厂商名称、启停或默认项。设为默认会替换原默认品牌","product.view product.write",(db,a,i,k)=>ProductBrandService.SaveWithinAsync(db,a,i));
        Write<Category>("save_product_category","operation","新增或修改产品分类，核对上级分类和启停状态","product.view product.write",(db,a,i,k)=>ProductCategoryService.SaveWithinAsync(db,a,i));
        Write<Product>("save_product","product","修改型号资料，先读取现有完整资料和版本","product.view product.write",(db,a,i,k)=>WorkspaceService.SaveProductWithinAsync(db,a,i));
        Write<Parameters>("save_product_parameters","product","更新型号的技术参数，保留仍适用的参数","product.view product.write",(db,a,i,k)=>WorkspaceService.SaveParameterValuesWithinAsync(db,a,i.ProductId,i.Version,i.Values));
        Write<ParameterDefinition>("save_parameter_definition","operation","维护产品分类的参数定义。新增时 id 传新的 UUID、version=0；修改时传现有 id 和 version。categoryId 来自 list_product_categories；key 只能使用字母、数字、点、下划线、斜线和短横线，中文名称填 label；kind 为 Number/Text/Boolean，unit 仅用于 Number；新增要求分类启用","product.view product.write",(db,a,i,k)=>WorkspaceService.SaveParameterDefinitionWithinAsync(db,a,i));
        Write<SkuRemoval>("delete_sku","operation","删除指定 SKU，先确认型号、规格编码和引用影响；传入型号和规格的当前版本","product.view product.delete",(db,a,i,k)=>WorkspaceService.DeleteSpecificationWithinAsync(db,a,i.ProductId,i.Version,i.SpecificationId,i.SpecificationVersion));
        Write<AliasInput>("submit_product_alias","operation","提交产品叫法和出处，审核通过后用于产品匹配","product.view product.alias.submit",(db,a,i,k)=>WorkspaceService.SubmitAliasWithinAsync(db,a,new(){Id=k,ProductId=i.ProductId,Term=i.Term,Source=i.Source}),additiveOnly:true);
        Write<AliasReview>("review_product_alias","operation","审核产品叫法，说明采用或驳回的原因","product.view product.alias.review",(db,a,i,k)=>WorkspaceService.ReviewAliasWithinAsync(db,a,i.SubmissionId,i.Version,i.ProductId,i.Approve,i.Reason,i.AcknowledgeAmbiguity));
        Write<AliasDisable>("disable_product_alias","operation","停用已生效的叫法，之后不再用于匹配","product.view product.alias.review",(db,a,i,k)=>WorkspaceService.DisableAliasWithinAsync(db,a,i.ProductId,i.Version,i.Term,i.Reason));
        Write<SigningParty>("save_signing_party","operation","维护本公司签约主体资料和默认项","business.setting",SigningPartyService.SaveWithinAsync);
        Write<LoanDraft>("save_loan","operation","登记或修改租借台账，核对借出数量和到期日","loan.view loan.write",async(db,a,i,k)=>i.Version==0?await LoanService.CreateWithinAsync(db,a,i,k):await LoanService.UpdateWithinAsync(db,a,i,await LoanService.Load(db,a,i.Id),k));
        Write<KnowledgeMaintenance>("act_knowledge","operation","retry 重新提取，index-retry 重建索引，cancel 取消处理，remove 移除资料。移除前确认所有版本将停止访问并填写原因","knowledge.view knowledge.write",(db,a,i,k)=>KnowledgeService.ActWithinAsync(db,a,new(i.Id,i.Version,k,i.Reason),i.Action));
        Write<CorrectionSubmit>("submit_knowledge_correction","operation","将核对后的 OCR 校对内容提交为新版本","knowledge.view knowledge.write",(db,a,i,k)=>KnowledgeCorrectionService.SubmitWithinAsync(db,a,i.DocumentId,i.Revision,k));
        Write<FinishDelivery>("complete_delivery_work","operation","登记交付任务完成情况","order.view deliverywork.complete",(db,a,i,k)=>DeliveryWorkService.CompleteWithinAsync(db,a,i.OrderId,i.Id,i.Version,k,i.Note));
        Write<DeliveryWork>("save_delivery_work","operation","分配订单交付任务","order.view deliverywork.assign",DeliveryWorkService.SaveWithinAsync);
        Command(BusinessAgentCommands.ReturnLoan);
        Command(BusinessAgentCommands.CloseLoan);
        Command(BusinessAgentCommands.ConfirmServiceCompletion);
        Command(BusinessAgentCommands.ReverseServiceCompletion);
        Command(BusinessAgentCommands.SetKnowledgeScope);
        Command(BusinessAgentCommands.ChangeKnowledgeAccess);
        Command(BusinessAgentCommands.SaveKnowledgeCorrection);
        Command(BusinessAgentCommands.SaveDocumentComment);
        Command(BusinessAgentCommands.ShareDocument);
        Command(BusinessAgentCommands.CreateWorkItem);
        Command(BusinessAgentCommands.ActWorkItem);
        Command(BusinessAgentCommands.AssignDeliveryMembers);
        Command(BusinessAgentCommands.SelectContractBody);
        Command(BusinessAgentCommands.LinkShipmentReceipt);

        Write<OrderDeliveryPlan>("save_order_delivery","order","更新订单收货资料和明细交期，说明地址变更原因","order.view order.write",(db,a,i,k)=>SalesService.SaveDeliveryPlanWithinAsync(db,a,i,"order.delivery.plan",i),serverKey:true);
        Write<ProductKnowledgeLink>("link_product_document","operation","将已有资料关联至产品","product.view knowledge.view knowledge.write",(db,a,i,k)=>KnowledgeService.ChangeProductLinkWithinAsync(db,a,i,true),serverKey:true);
        Write<ProductKnowledgeLink>("unlink_product_document","operation","解除产品与资料的关联","product.view knowledge.view knowledge.write",(db,a,i,k)=>KnowledgeService.ChangeProductLinkWithinAsync(db,a,i,false),serverKey:true);

        Write<KnowledgeFile>("save_knowledge_file","operation","登记资料或为已有资料添加版本，关联型号填 productId。"+fileInput,"knowledge.view knowledge.write",async(db,a,i,k)=>
        {
            var file=await db.ConsumeUploadAsync(a,i.FileId);
            return await KnowledgeService.SaveUploadWithinAsync(db,a,new(i.DocumentId,i.Version,k,i.Title){ProductId=i.ProductId,Visibility=i.Visibility},
                new(){Id=Guid.NewGuid(),Name=file.Name,Data=file.Data});
        });
        Write<ProductPicture>("change_product_image","operation","更新图片说明、设为封面或移除图片；action 为 update、cover 或 remove","product.view product.write",(db,a,i,k)=>WorkspaceService.ChangeImageWithinAsync(db,a,i.ProductId,i.ImageId,i.Version,i.Action,i.Caption,i.SortOrder));
        Command(BusinessAgentCommands.ReleaseAdvanceShipment);
        Command(BusinessAgentCommands.LinkShipmentOrder);
        foreach(var commercial in new[]{"quotation","order"})
            Write<CopyDocument>("copy_"+commercial,commercial,"以现有单据为来源复制一份新草稿",commercial+".view "+commercial+".write "+commercial+".amount.read",(db,a,i,k)=>SalesService.CopyWithinAsync(db,a,new(commercial,i.Id,i.Version,k)),additiveOnly:true);
        Read<HelpTopic>("usage_help","按主题查询当前账号可见的功能和使用步骤","",(s,q)=>s.run.Read<object>((db,a)=>Task.FromResult<object>(new{version=AgentHelpCatalog.Version,topics=AgentHelpCatalog.For([a]).Select(t=>new{t.Key,t.Title}),instructions=AgentHelpCatalog.For([a],q.Topic)})));
        Register<Save<TrialJob>>("generate_template_trials","按当前已校对的模板版本生成三组试打样张。"+retryAdvice,"template.manage",false,false,async(s,raw)=>{
            var request=Parse<Save<TrialJob>>(raw);
            var id=DocumentFlowService.StableId($"{s.userToken:N}/{request.RequestId:N}");
            var receipt=s.JobReceipt("generate_template_trials",request.RequestId,raw);
            await s.trials!.GenerateAsync(request.Input.TemplateId,request.Input.Version,s.requestCancellation,id,receipt);
            var job=(await s.trials.ListAsync(request.Input.TemplateId)).SingleOrDefault(t=>t.Id==id)??throw new RuleViolation("样张已清理。");
            return new{job.Id,job.Status,job.Error,artifacts=job.Artifacts.Select(f=>new{f.Id,f.Scenario,f.Format,f.Size})};
        });
        Register<Save<PrintJob>>("generate_document_output","使用已发布模板生成报价、合同或发货单文件。先用 get_document_output_options 核对版本和模板。需要固定版式或合同审批正文时 pdf 填 true。"+retryAdvice,"template.use",false,false,async(s,raw)=>
        {
            var request=Parse<Save<PrintJob>>(raw);
            if(request.RequestId==Guid.Empty)throw new RuleViolation("请提供有效的 requestId。","invalid_arguments");
            var input=request.Input;
            var key=DocumentFlowService.StableId($"{s.userToken:N}/{request.RequestId:N}");
            var receipt=s.JobReceipt("generate_document_output",request.RequestId,raw);
            var id=await s.printing!.GenerateAsync(new(input.Target,input.Version,input.PublicationId,key){Pdf=input.Pdf},s.requestCancellation,receipt);
            return await s.run.Read<object>(async(db,a)=>{
                var f=await DocumentPrintService.ReadOutputWithinAsync(db,a,id);
                return new{f.Id,f.State,f.Error,f.Format,officePath=f.HasOffice?$"mcp/outputs/{id}":null,pdfPath=f.HasPdf?$"mcp/outputs/{id}?pdf=true":null};
            });
        });
        BindWrite<TemplateFileInput>("save_print_template","operation","上传或修订报价、合同、发货单的 Office 模板。修改已有模板时传当前版本。"+fileInput,"template.manage",(s,db,a,i,k)=>s.SaveTemplate(db,a,i,k));
        Write<TemplateCommand>("act_print_template","operation","按当前模板版本完成字段核对 complete、发布 publish、停用 disable、清理历史样张 cleanup_trials 或设置默认 set_default。发布时须实际核对样张并提交核对结果","template.manage",async(db,a,i,k)=>{
            if(i.Action=="apply_patch")throw new RuleViolation("修改字段映射请使用 apply_template_patch。","invalid_arguments");
            await TemplateActionService.Save(db,a,new(i.TemplateId,i.Version,i.Action,null,k,null,i.TrialId,i.Language,i.DefaultRevision,i.LayoutChecked,i.FieldsChecked,i.SamplesCleared));
            return i.TemplateId;
        });
        Write<PatchInput>("apply_template_patch","operation","修改当前模板修订的字段映射，使用 read_print_template_mapping 返回的结构、版本和修订标识","template.manage",async(db,a,i,k)=>{
            a.Require("template.manage");
            var template=await db.TemplateAsync(a.CompanyId,i.TemplateId)??throw new RuleViolation("模板不存在。");
            await TemplateActionService.ApplyPatch(db,a,template,i.Patch);
            return i.TemplateId;
        });
        Read<TrialRead>("read_template_trial","读取指定模板样张的文字与结构，供核对字段及表格","template.manage",(s,q)=>s.ReadTrial(q));
        Write<FileRename>("rename_knowledge_file","operation","更改指定资料版本的原件名称，保留扩展名及文件内容","knowledge.view knowledge.write",async(db,a,i,k)=>{
            var draft=await FileRenameService.PrepareKnowledge(db,a,i.VersionId,i.Name);
            BusinessExecutor.Version(draft.Version,i.DocumentVersion);
            await db.RenameKnowledgeFileAsync(a,draft);
            return draft.Id;
        });
        Read<PrintOptions>("get_document_output_options","查看已发布模板、默认模板及当前单据的历史打印输出","template.use",(s,q)=>s.run.Read<object>(async(db,a)=>DocumentPrintService.AgentOptions(q.Target,await DocumentPrintService.GetWithinAsync(db,a,q.Target,q.Language,q.OutputPage))));
        Read<TemplateLookup>("list_print_templates","按单据类型、名称或文件名查询打印模板，每页 20 项","template.manage",(s,q)=>s.run.Read<object>(async(db,a)=>{
            a.Require("template.manage"); _=TemplateFields.For(q.Kind); Rules.Length(q.Search,80);
            if(q.Page is <1 or >1000000)throw new RuleViolation("页码无效。","invalid_arguments");
            var templates=(await db.TemplatesAsync(a.CompanyId,q.Kind)).Where(t=>t.Name.Contains(q.Search,StringComparison.OrdinalIgnoreCase)||t.Filename.Contains(q.Search,StringComparison.OrdinalIgnoreCase)).ToArray();
            return new{total=templates.Length,items=templates.Skip((q.Page-1)*20).Take(20).Select(t=>new{t.Id,t.Kind,t.Name,t.Version,t.Revision,t.State,t.Filename,t.PublishedId})};
        }));
        Read<IdInput>("read_template_status","查看模板字段校对进度、缺失字段和当前状态","template.manage",(s,q)=>s.run.Read<object>(async(db,a)=>{a.Require("template.manage");return AgentService.TemplateSummary(await db.TemplateAsync(a.CompanyId,q.Id)??throw new RuleViolation("模板不存在或不可访问。"));}));
        Read<IdInput>("read_print_template_mapping","读取模板的字段映射及可用于核对的结构","template.manage",(s,q)=>s.run.Read<object>(async(db,a)=>{a.Require("template.manage");return AgentService.MappingContext(await db.TemplateAsync(a.CompanyId,q.Id)??throw new RuleViolation("模板不存在或不可访问。"));}));

        foreach(var kind in new[]{"quotation","order","contract","shipment"})
        {
            Write<DocumentFile>("attach_"+kind+"_file","operation","将原件添加到单据，先核对类别以及附件是否含价。"+(kind=="contract"?AttachmentService.ArchivedContractUploadDescription:"")+fileInput,kind+".view "+kind+".attachment.upload",async(db,a,i,k)=>
                await AttachmentService.SaveUploadWithinAsync(db,a,new(new(kind,i.Id,i.VersionId),i.Version,k,i.Category,i.Description,i.ContainsPrices,i.ContentChecked),await db.ConsumeUploadAsync(a,i.FileId)),additiveOnly:true);
            Write<DeleteAttachment>("remove_"+kind+"_attachment","operation","移除已选附件，先说明文件名和移除影响，填写原因。删除关联后不可恢复，操作记入审计，无其他引用的文件由统一回收任务释放空间。正在作为凭证的文件受业务规则保护",kind+".view "+kind+".attachment.remove",async(db,a,i,k)=>
            {
                var file=await AttachmentService.DownloadWithinAsync(db,a,i.AttachmentId);
                if(file.Target.Kind!=kind)throw new RuleViolation("附件不属于所选单据类型。");
                return await AttachmentService.RemoveWithinAsync(db,a,new(i.AttachmentId,i.Version,k,i.Reason));
            });
            if(kind is "contract" or "shipment")
            {
                Write<ReplaceEvidence>("replace_"+kind+"_evidence","operation",AttachmentService.ReplacementDescription+(kind=="contract"?AttachmentService.ContractReplacementDescription+"用 /files 上传新文件后填 uploadFileId。replacementId 与 uploadFileId 二选一。":""),kind+".view "+kind+".attachment.remove "+kind+".attachment.upload",async(db,a,i,k)=>{
                    if(i.UploadFileId is Guid upload&&upload!=Guid.Empty)
                    {
                        if(kind!="contract")throw new RuleViolation("上传新文件仅用于合同正文或签署件更正。","invalid_arguments");
                        if(i.ReplacementId is Guid existing&&existing!=Guid.Empty)throw new RuleViolation("replacementId 与 uploadFileId 只能填写一个。","invalid_arguments");
                        var uploaded=await db.ConsumeUploadAsync(a,upload);
                        return await AttachmentService.ReplaceWithFileWithinAsync(db,a,new(i.AttachmentId,i.Version,k,i.Reason),uploaded);
                    }
                    if(i.ReplacementId is not Guid replacement||replacement==Guid.Empty)throw new RuleViolation("请填写已上传的新附件 replacementId 或待归档文件 uploadFileId。","invalid_arguments");
                    var file=await AttachmentService.DownloadWithinAsync(db,a,replacement);
                    if(file.Target.Kind!=kind)throw new RuleViolation("新附件不属于所选单据类型。");
                    return await AttachmentService.ReplaceWithinAsync(db,a,new(i.AttachmentId,replacement,i.Version,k,i.Reason));
                });
                Write<CleanEvidence>("cleanup_"+kind+"_evidence","operation",AttachmentService.ReplacedCleanupDescription,kind+".view "+kind+".attachment.remove",async(db,a,i,k)=>{
                    if(i.Target.Kind!=kind)throw new RuleViolation("附件不属于所选单据类型。");
                    return await AttachmentService.CleanupReplacedWithinAsync(db,a,new(i.Target,i.AttachmentId,i.Version,k,i.Reason));
                },removal:true);
            }
            Read<IdInput>(kind+"_actions","查看这张单据下一步可以做什么，以及每个操作的 transition 和必填项",kind+".view",async(s,q)=>await s.flows.GetAvailableActionsAsync(new(kind,q.Id)));
            Read<Materials>(kind+"_action_materials","查看这一步可以选哪些附件、填多少数量",kind+".view",async(s,q)=>await s.actions.GetMaterialsAsync(new(kind,q.Id),q.Transition));
            Write<ActionInput>("act_"+kind,kind,$"执行 {kind}_actions 中选好的操作，传对应的 transition 和单据原版本。告诉用户操作后单据会是什么状态，还会影响哪些记录。"+(kind=="contract"?BusinessAgentQueries.ContractOrderApproval:""),kind+".view",(db,a,i,k)=>DocumentActionService.ExecuteWithinAsync(db,a,new(kind,i.Id,i.Version,k,i.Transition,i.Note,i.Date,i.FileId){Checked=i.Checked,Quantities=i.Quantities??[],FlowVersion=i.FlowVersion,DefinitionId=i.DefinitionId}));
            Read<DeleteItem>("check_delete_"+kind,BusinessAgentQueries.Deletion+"allowed 为 false 时告诉用户 reason，不再往下删。可以删时，用 action 和 explanation 解释执行后会发生什么",kind+".view "+kind+".delete",async(s,q)=>await s.workspace.PreviewDeleteAsync(kind,[q]));
            Write<Remove>("delete_"+kind,kind,$"先用 check_delete_{kind} 检查这张单据的当前版本。可以删时，告诉用户单号、删了会怎样。用户确认后传入检查返回的 action。已经确认过相同结果就不用再问。版本或结果变了，重新检查并确认",kind+".view "+kind+".delete",async(db,a,i,k)=>{
                await WorkspaceService.DeleteWithinAsync(db,a,kind,[new(i.Id,i.Version)],new Dictionary<Guid,string>{{i.Id,i.Action}},i.Reason);return i.Id;
            },removal:true);
        }
        return result;
    }

    readonly DocumentActionService actions=new(user,database);
    readonly KnowledgeService knowledge=new(user,database,embedding);
    readonly ServiceCompletionService completions=new(user,database);
    readonly SystemOperationsService system=new(user,database,probe,embedding);
    readonly SigningPartyService parties=new(user,database);

    // Fingerprint the wire input before DTO defaults generate new ids or dates. Writes and receipts commit together.
    async Task<object> ExecuteAsync(string tool,string kind,Guid key,JsonElement raw,Func<IWorkspace,Actor,Task<Guid>> write,bool removal,Func<IWorkspace,Actor,Task>? checkReplay=null)
    {
        var hash=BusinessExecutor.Fingerprint(new{tool,args=Canonical(raw)});
        return await run.Write<object>(async(db,a)=>
        {
            if(!Tools[tool].Visible(a))throw new RuleViolation("权限已变更。","access_denied");
            var action="mcp."+user.Identity.Id.ToString("N");
            var previous=await db.SalesResultAsync(a.Id,action,key,hash);
            if(previous.HasValue&&checkReplay is not null)await checkReplay(db,a);
            var id=previous??await write(db,a);
            if(previous is null)
            {
                await db.RecordSalesResultAsync(a.Id,action,key,hash,id);
                await db.NoteTokenWriteAsync(a,user.Identity,tool,id);
            }
            if(removal)return new{id,processed=true,replayed=previous.HasValue};
            // Other modules return a command receipt only. Replaying it never reads a stored business snapshot.
            if(kind=="operation")return new{id,processed=true,replayed=previous.HasValue};
            if(kind=="product")
            {
                a.Require("product.view");
                var p=await db.ProductAsync(a.CompanyId,id,false)??throw new RuleViolation("产品不可访问。");
                return new{id,number=p.Code,p.Version,url=$"/products/{id}",replayed=previous.HasValue};
            }
            if(kind=="customer")
            {
                var c=await db.CustomerAsync(a.CompanyId,id)??throw new RuleViolation("客户不可访问。");
                ResourceAuthorization.For("customer",c.Access).Require(a,"customer.view");
                return new{id,number=c.Code,c.Version,url=$"/customers/{id}",replayed=previous.HasValue};
            }
            var result=await BusinessDocumentResult.ReadAsync(db,a,kind,id);
            return new{id,result.Number,result.Version,result.BusinessState,url=$"/{kind}s/{id}",replayed=previous.HasValue};
        },tool);
    }
    static object? Canonical(JsonElement element)=>element.ValueKind switch
    {
        JsonValueKind.Object=>element.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal).ToDictionary(p=>p.Name,p=>Canonical(p.Value)),
        JsonValueKind.Array=>element.EnumerateArray().Select(Canonical).ToArray(),
        _=>element
    };
}
