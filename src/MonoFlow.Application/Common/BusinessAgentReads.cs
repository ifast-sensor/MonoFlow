using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// Read callbacks only collect observed IDs and versions. The chat caller owns persistence.
internal sealed record SharedBusinessRead(AgentTool Tool, Func<Actor,bool> Visible,
    Func<IWorkspace,Actor,IReadOnlyList<Actor>,JsonElement,AgentGuard,Task<(string Text,bool Prepared)>> Read);
internal static class BusinessAgentReads
{
    static JsonElement Schema(string json) { using var doc=JsonDocument.Parse(json); return doc.RootElement.Clone(); }
    static bool CanCollaborate(Actor a)=>a.Has("quotation.view") || a.Has("order.view") || a.Has("contract.view");
    static bool CanViewDocument(Actor a)=>CanCollaborate(a) || a.Has("shipment.view");
    internal static readonly SharedBusinessRead DocumentHistory = new(
        new("get_document_history","用于读取单据的修订、流程、交接、冲正、履约异常、结束阻断或确认快照；只读。sections 按单据类型选择：报价和合同有修订版本，报价/订单/合同有交接，发货有冲正，订单有履约异常、结束阻断和确认快照。交接需要金额读取权限；阻断预检需要提供 blockerAction（cancel 或 close）并具备对应权限，只检查阻断条件，不会取消或关闭订单。没有权限的部分不返回。订单没有修订版本，历史差异使用确认快照；快照只读取已有记录，不为历史订单补写。需要读取旧报价或合同正文时，用 get_quotation 或 get_contract 的 revision 参数。结果按时间倒序并限制条数。当前单据内容和可用动作用对应 get_ 工具；本工具只读历史。",JsonSerializer.SerializeToElement(new{type="object",additionalProperties=false,properties=new{kind=new{type="string",@enum=new[]{"quotation","order","contract","shipment"}},id=new{type="string",format="uuid"},sections=new{type="array",minItems=1,maxItems=7,uniqueItems=true,items=new{type="string",@enum=AgentService.HistorySections}},blockerAction=new{type=new[]{"string","null"},@enum=new[]{"cancel","close"},description="查询 blockers 时必填"},page=new{type="integer",minimum=1,maximum=20,description="可选页码，默认 1，修订每页 20 条，其他列表每页 50 条"}},required=new[]{"kind","id","sections"}})),
        a => CanViewDocument(a), AgentService.QueryDocumentHistory);
    internal static readonly SharedBusinessRead DocumentCollaboration = new(
        new("get_document_collaboration","只读报价、订单、合同的负责人、协作人、可分配任务类型及交接记录。先 search_quotations/search_orders 等定位并读详情获取 UUID。群聊按共同可见范围返回，交接记录须有金额权限。商务协作不等于客户协作或交付经办人，明细、金额和状态用对应 get_ 工具。",Schema("""{"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":["quotation","order","contract"]},"id":{"type":"string","format":"uuid"}},"required":["kind","id"]}""")),
        a => CanCollaborate(a), AgentService.QueryDocumentCollaboration);
    internal static readonly SharedBusinessRead WorkItems = new(
        new("list_work_items","用于列出商务待办，默认只看本人；只读。可按单据过滤；按单据过滤需要该单据的查看和金额权限。待办是协作提醒，不改变单据状态。返回待办 id、单据、执行人、内容、截止日期、状态和版本；完成或取消使用返回的 id，版本由服务端核对。群聊只返回全体成员共同可见的待办。单据历史和流程用 get_document_history；订单交付待办用 get_order_delivery；本工具是商务待办。",Schema("""{"type":"object","additionalProperties":false,"properties":{"mine":{"type":"boolean","description":"true 只看本人待办；false 看当前范围内的全部待办"},"status":{"type":"string","enum":["all","open","completed","cancelled"]},"page":{"type":"integer","minimum":1,"maximum":100},"kind":{"type":["string","null"],"enum":["quotation","order","contract",null],"description":"可选：限定单据类型，必须与 documentId 同时提供"},"documentId":{"type":["string","null"],"format":"uuid","description":"可选：已查询单据的 UUID，必须与 kind 同时提供"}},"required":["mine","status","page"]}""")),
        a => new[]{"quotation","order","contract"}.Any(k=>a.Has(k+".view") && a.Has(k+".amount.read")), AgentService.QueryWorkItems);
    internal static readonly SharedBusinessRead OrderDelivery = new(
        new("get_order_delivery","只读已查询订单的交付经办人和交付任务（id、执行人、内容、期限、状态、版本）；查看名单不授予指派权限。经办人与商务协作人独立。只有已确认的订单可以分配交付任务，任务只能由执行人标记完成；订单明细及剩余量用 get_order，发货物流用 get_shipment。",Schema("""{"type":"object","additionalProperties":false,"properties":{"orderId":{"type":"string","format":"uuid"}},"required":["orderId"]}""")),
        a => a.Has("order.view"), AgentService.QueryOrderDelivery);
    internal static readonly SharedBusinessRead DocumentComments = new(
        new("list_document_comments","用于读取报价、订单或合同的评论；只读。先按同类型 search/get 定位单据；评论需要单据查看和金额读取权限。按时间返回评论 id、作者、正文、版本和更新时间；评论不是审批意见，不改变单据状态，也不会推进流程。修改只能编辑本人评论。流程记录用 get_document_history。",Schema("""{"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":["quotation","order","contract"]},"id":{"type":"string","format":"uuid"}},"required":["kind","id"]}""")),
        a => new[]{"quotation","order","contract"}.Any(k=>a.Has(k+".view") && a.Has(k+".amount.read")), AgentService.QueryDocumentComments);
    internal static readonly SharedBusinessRead KnowledgeDocument = new(
        new("get_knowledge_document","用于读取单份资料的元数据、版本列表、提取/索引状态、适用范围、可见性和是否可维护；只读。documentId 来自 list_knowledge_documents。正文结论仍使用 search_knowledge 核对原文；本工具不返回原件内容。版本列表用于选择校对或客户发布版本；新版本、适用范围、移除和校对分别使用对应准备工具。客户发布状态不等于内部可检索状态。浏览清单用 list_knowledge_documents；本工具读元数据和版本。",Schema("""{"type":"object","additionalProperties":false,"properties":{"documentId":{"type":"string","format":"uuid"}},"required":["documentId"]}""")),
        a => a.Has("knowledge.view"), AgentService.QueryKnowledgeDocument);
    internal static readonly SharedBusinessRead KnowledgeCorrection = new(
        new("get_knowledge_correction","用于分页读取资料最新版本的 OCR 校对内容；只读。返回校对修订号、来源版本、总段数、每段索引、来源位置、上下文、OCR 证据和当前正文。修改只提交需要更正的段索引和新正文。校对只允许改正文，不能改段数、来源位置、上下文或 OCR 证据。正文可能较长，按段读取，不要一次请求全部内容。",Schema("""{"type":"object","additionalProperties":false,"properties":{"documentId":{"type":"string","format":"uuid"},"page":{"type":"integer","minimum":1,"maximum":1000,"description":"可选页码，默认 1，每页 5 段"}},"required":["documentId"]}""")),
        a => a.Has("knowledge.view"), AgentService.QueryKnowledgeCorrection);
    internal static readonly SharedBusinessRead ProductBrands = new(
        new("list_product_brands","查询厂商／品牌目录，返回真实 id、名称、启用状态、默认项及版本。用于产品选择和目录维护，包含停用项以避免重复创建；不是采购供应商档案。只读。",Schema("""{"type":"object","properties":{},"additionalProperties":false,"required":[]}""")),
        a => a.Has("product.view"), AgentService.QueryProductBrands);
    internal static readonly SharedBusinessRead ProductAliases = new(
        new("list_product_aliases","查询产品叫法提交记录及审核状态，返回 submissionId 对应的 id、version、term、source、reason 和关联型号。productId 指定型号时同时返回其当前 activeAliases；status 只筛选提交记录，approved 不表示别名现在仍启用。productId=null 查询全公司审核队列，需 product.alias.review。search 留空浏览，按 page 分页。别名属于产品型号，不直接指定 SKU；已有 get_product 也返回生效别名。只读，不修改。",Schema("""{"type":"object","additionalProperties":false,"properties":{"productId":{"type":["string","null"],"format":"uuid"},"status":{"type":"string","enum":["all","pending","approved","rejected"]},"search":{"type":"string","maxLength":100},"page":{"type":"integer","minimum":1,"maximum":1000000}},"required":["productId","status","search","page"]}""")),
        a => a.Has("product.view"), AgentService.QueryProductAliases);
    internal static readonly SharedBusinessRead Inbox=new(
        new("list_inbox","用于读取本人的待办或通知收件箱；只读，仅供本人读取。section=tasks 包含商务、交付和流程待办；notifications 包含业务、群聊及自动化结果通知。可按搜索词和页码过滤；默认只看未结束待办或未读通知，history=true 包含历史。查看不会把通知标为已读或忽略，也不会完成待办。商务待办详情和版本用 list_work_items，订单交付待办用 get_order_delivery；要更新商务待办或交付任务，分别使用 prepare_work_item 或 prepare_delivery_action。收件箱是个人视图，不授予单据权限，也不代表审批意见。",Schema("""{"type":"object","additionalProperties":false,"properties":{"section":{"type":"string","enum":["tasks","notifications"]},"search":{"type":"string","maxLength":100},"page":{"type":"integer","minimum":1,"maximum":100},"history":{"type":"boolean","description":"默认 false；true 包含已读通知或已结束待办"}},"required":["section"]}""")),
        a=>!a.IsCustomer && a.Active, (db,a,audience,args,observed)=>AgentService.ReadPersonalInbox(db,a,args));
    internal static readonly SharedBusinessRead People=new(
        new("search_people","按姓名或登录名查找本公司启用同事，客户资料用 search_customers。指定 kind、documentId 和 taskType 可检查该同事能否承接这张单据的任务。",Schema("{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"search\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":100,\"description\":\"必填非空查询词：同事姓名或登录名，不能填空字符串；核对已有资料后仍无线索才询问\"},\"kind\":{\"type\":\"string\",\"enum\":[\"quotation\",\"order\",\"contract\"]},\"documentId\":{\"type\":\"string\",\"format\":\"uuid\"},\"taskType\":{\"type\":\"string\",\"enum\":[\"business\",\"delivery\"]},\"page\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100,\"description\":\"可选页码，默认 1；省略该键即可\"}},\"required\":[\"search\"]}")),
        a=>!a.IsCustomer && a.Active, AgentService.QueryPeople);
    internal static readonly IReadOnlyDictionary<string,SharedBusinessRead> ByName =
        new[]{DocumentHistory,People,Inbox,DocumentCollaboration,WorkItems,OrderDelivery,DocumentComments,KnowledgeDocument,KnowledgeCorrection,ProductBrands,ProductAliases}.ToDictionary(r=>r.Tool.Name);
}
