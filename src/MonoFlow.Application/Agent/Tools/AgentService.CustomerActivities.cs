using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
    static void AddCustomerActivityTools(Actor actor, List<AgentTool> tools)
    {
        if (actor.IsCustomer || !actor.Has("customer.view")) return;
        tools.Add(new("list_customer_activities", "读取客户沟通记录，无需报价或订单。customerId 可省略以查询共同可见的记录；指定客户前先 search_customers/get_customer 定位。返回实际沟通日期、方式、联系人、正文、下一步约定、可选约定联系日期及 id。日期为空表示未约定，不推测客户意向。修改使用 prepare_customer_activity。", ToolSchema("""
            {"type":"object","additionalProperties":false,"properties":{"customerId":{"type":["string","null"],"format":"uuid"},"search":{"type":"string","maxLength":100},"from":{"type":["string","null"],"format":"date"},"through":{"type":["string","null"],"format":"date"},"page":{"type":"integer","minimum":1,"maximum":100}},"required":[]}
            """)));
        tools.Add(new("check_customer_follow_up", "只读检查当前共同可见的启用客户，以每个客户最近一次实际沟通为准。lastContactBefore 筛选早于该日或尚无沟通记录的客户；followUpThrough 筛选最近记录约定在该日及以前联系的客户；两项同时提供时取并集。均省略则列出客户最近沟通，包含尚无记录的客户。没有后续记录不等于没有跟进；只表示系统记录，不能据此断言没有跟进、事项未完成或客户已放弃。需核实正文时用 list_customer_activities。不会创建待办、提醒或定时检查。", ToolSchema("""
            {"type":"object","additionalProperties":false,"properties":{"search":{"type":"string","maxLength":100},"lastContactBefore":{"type":["string","null"],"format":"date"},"followUpThrough":{"type":["string","null"],"format":"date"},"page":{"type":"integer","minimum":1,"maximum":100}},"required":[]}
            """)));
        if (actor.Has("customer.write")) tools.Add(new("prepare_customer_activity", "准备新增或修改一条客户沟通记录。无需报价订单，不创建待办或定时任务。先查询客户；修改还须查询原记录，版本由服务端核对，且只能修改本人记录。正文只整理用户说明或其提供的沟通材料中的事实，不补猜预算、意向或完成情况。修改提交完整记录。", ToolSchema("""
            {"type":"object","additionalProperties":false,"properties":{"customerId":{"type":"string","format":"uuid","description":"已查询客户的 id。"},"id":{"type":["string","null"],"format":"uuid","description":"新增省略；修改使用 list_customer_activities 返回的记录 id。"},"occurredOn":{"type":"string","format":"date","description":"实际沟通日期，yyyy-MM-dd。"},"channel":{"type":"string","enum":["phone","wechat","visit","email","other"],"description":"沟通方式：电话、微信、拜访、邮件、其他。"},"contactName":{"type":"string","maxLength":80,"description":"联系人；未知填空字符串。"},"title":{"type":"string","minLength":1,"maxLength":100,"description":"沟通主题。"},"body":{"type":"string","minLength":1,"maxLength":4000,"description":"沟通内容，仅整理用户说明或其提供的沟通材料中的事实。"},"nextStep":{"type":"string","maxLength":1000,"description":"已约定的下一步；未约定省略或留空。"},"followUpOn":{"type":["string","null"],"format":"date","description":"约定联系日期，yyyy-MM-dd；未约定省略或填 null。"}},"required":["customerId","occurredOn","channel","contactName","title","body"]}
            """)));
    }
    static int ActivityPage(JsonElement args)
    {
        var page = args.TryGetProperty("page", out var node) ? ReadInteger(node, "$.page") : 1;
        if (page is < 1 or > 100) throw new ToolArgumentsException("$.page", expected: "1～100 的页码");
        return (int)page;
    }
    static DateOnly? ActivityDate(JsonElement args, string name) => args.TryGetProperty(name, out var node) ? ReadOptionalDate(node, "$." + name) : null;
    const string ActivityScope = "仅为系统已记录的沟通。没有后续记录不等于没有跟进；约定日期不代表任务未完成。不会生成待办或定时检查。";
    static async Task<(string Text, bool Prepared)> QueryCustomerActivities(IWorkspace db, Actor actor, IReadOnlyList<Actor> audience, Guid conversation, string tool, JsonElement args, AgentGuard guard, bool persist, EmbeddingQuery? queryVector = null)
    {
        CustomerActivityService.RequireInternal(actor);
        object body;
        if (tool == "check_customer_follow_up")
        {
            CheckOptional(args, [], "search", "lastContactBefore", "followUpThrough", "page");
            var q = new CustomerFollowUpQuery { Search = OptionalText(args, "search") ?? "", LastContactBefore = ActivityDate(args, "lastContactBefore"), FollowUpThrough = ActivityDate(args, "followUpThrough"), Page = ActivityPage(args) };
            var page = await CustomerActivityService.CheckWithinAsync(db, audience, q);
            foreach (var row in page.Items) guard.Customers.Add(row.CustomerId);
            body = new { page.Items, page.Total, page.Page, page.PageSize, scope = ActivityScope };
        }
        else
        {
            CheckOptional(args, [], "customerId", "search", "from", "through", "page");
            var id = OptionalReference(args, "customerId");
            if (id.HasValue && !guard.Customers.Contains(id.Value)) throw new ToolArgumentsException("$.customerId", expected: "先查询客户，使用查询返回的客户 UUID");
            var q = new CustomerActivityQuery { CustomerId = id, Search = OptionalText(args, "search") ?? "", From = ActivityDate(args, "from"), Through = ActivityDate(args, "through"), Page = ActivityPage(args), BusinessSearch = BusinessSearchService.Context(queryVector, audience) };
            var page = await CustomerActivityService.PageWithinAsync(db, audience, q);
            foreach (var row in page.Items) { guard.Customers.Add(row.CustomerId); guard.MasterEdits["customer_activity/" + row.Id] = row.Version; }
            body = new { mode = page.SearchMode, page.Items, page.Total, page.Page, page.PageSize, scope = ActivityScope };
        }
        if (persist) await db.UpdateAgentGuardAsync(actor, conversation, guard);
        return (JsonSerializer.Serialize(body, ContextJson), false);
    }
    static async Task<AgentMaintenancePreview> CustomerActivityPreview(IWorkspace db, Actor actor, CustomerActivityDraft input)
    {
        var (customer, old, draft) = await CustomerActivityService.ValidateWithinAsync(db, actor, input);
        object Fields(DateOnly date, string channel, string contact, string title, string body, string next, DateOnly? followUp) => new
        {
            沟通日期 = date, 沟通方式 = channel switch { "phone" => "电话", "wechat" => "微信", "visit" => "拜访", "email" => "邮件", _ => "其他" },
            联系人 = contact, 沟通主题 = title, 沟通内容 = body, 下一步约定 = next, 约定联系日期 = followUp
        };
        return new("customer_activity", input.Version == 0 ? "create" : "update", customer.Id, old?.Version ?? 0, customer.Code + " · " + customer.Name,
            old is null ? NullSnapshot : Snapshot(Fields(old.OccurredOn, old.Channel, old.ContactName, old.Title, old.Body, old.NextStep, old.FollowUpOn)),
            Snapshot(Fields(draft.OccurredOn, draft.Channel, draft.ContactName, draft.Title, draft.Body, draft.NextStep, draft.FollowUpOn)));
    }
    static async Task<(string Text, bool Prepared)> PrepareCustomerActivity(IWorkspace db, Actor requester, Actor executor, IReadOnlyList<Actor> audience, Guid conversation, AgentTurn running, JsonElement args, AgentGuard guard)
    {
        CheckOptional(args, ["customerId", "occurredOn", "channel", "contactName", "title", "body"], "id", "nextStep", "followUpOn");
        var customerId = ReadReference(args.GetProperty("customerId"), "$.customerId");
        if (!guard.Customers.Contains(customerId)) throw new ToolArgumentsException("$.customerId", expected: "已查询的客户 UUID");
        foreach (var viewer in audience) await CustomerActivityService.ReadCustomerWithinAsync(db, viewer, customerId);
        var id = OptionalReference(args, "id"); var version = 0L;
        if (id.HasValue && !guard.MasterEdits.TryGetValue("customer_activity/" + id, out version))
            throw new ToolArgumentsException("$.id", expected: "沟通记录查询返回的 id", actual: "记录引用尚未查询");
        var draft = new CustomerActivityDraft { Id = id ?? Guid.NewGuid(), CustomerId = customerId, Version = version, OccurredOn = ReadDate(args.GetProperty("occurredOn"), "$.occurredOn"), Channel = ReadText(args.GetProperty("channel"), "$.channel"), ContactName = ReadText(args.GetProperty("contactName"), "$.contactName"), Title = ReadText(args.GetProperty("title"), "$.title"), Body = ReadText(args.GetProperty("body"), "$.body"), NextStep = OptionalText(args, "nextStep") ?? "", FollowUpOn = ActivityDate(args, "followUpOn") };
        await AddModuleProposal(db, requester, executor, conversation, running, "customer_activity", version == 0 ? "create" : "update", draft, await CustomerActivityPreview(db, executor, draft));
        return ("客户沟通记录已准备，尚未保存；没有创建待办或定时检查。", true);
    }
    static async Task ReadCustomerActivityProposal(IWorkspace db, Actor actor, AgentProposal proposal) =>
        await CustomerActivityService.ReadCustomerWithinAsync(db, actor, JsonSerializer.Deserialize<CustomerActivityDraft>(proposal.PayloadJson)!.CustomerId);
    static async Task<Guid> ConfirmCustomerActivity(IWorkspace db, Actor actor, AgentProposal proposal, bool record)
    {
        var input = JsonSerializer.Deserialize<CustomerActivityDraft>(proposal.PayloadJson)!;
        var id = await CustomerActivityService.SaveWithinAsync(db, actor, input, proposal.Id);
        if (record) await db.ChangeAgentProposalAsync(actor, proposal.Id, "confirmed", id);
        return id;
    }
}
