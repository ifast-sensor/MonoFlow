using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

// Bulk removal for the knowledge library. These rules mirror KnowledgeService.Readable(write:true) plus the
// knowledge.remove requirement used by the single-document dialog, so the list, the review panel and the detail
// page cannot drift apart on who may remove what.
internal sealed partial class Workspace
{
    private async Task<DeletePreview> CheckKnowledgeRemoval(Actor a, DeleteItem item)
    {
        var d = await KnowledgeAsync(a.CompanyId, item.Id);
        if (d is null) return new(item.Id, "记录不可访问", "记录不存在或已无查看权限，请刷新列表。");
        var label = $"{d.Title} · V{d.Revision}";
        if (d.RemovedAt is not null) return new(item.Id, label, "资料已移除，请刷新列表。");
        if (!KnowledgeAccess.CanReadDocument(a, d)) return new(item.Id, "记录不可访问", "记录不存在或已无查看权限，请刷新列表。");
        if (a.IsCustomer || d.OwnerId != a.Id) return new(item.Id, label, "只有资料所有者可以移除本人资料。");
        if (!a.Has("knowledge.write")) return new(item.Id, label, "你可以查看此记录，但没有维护权限。");
        if (d.Version != item.Version) return new(item.Id, label, "记录已变化，请刷新列表后重新选择。");
        return new(item.Id, label, "");
    }
    private async Task RemoveKnowledgeAsync(Actor a, DeleteItem item, string reason)
    {
        var d = await KnowledgeAsync(a.CompanyId, item.Id) ?? throw new RuleViolation("记录不存在或已无查看权限，请刷新列表。");
        var check = await CheckKnowledgeRemoval(a, item);
        if (!check.Allowed) throw new RuleViolation(check.Reason);
        // Reuses the documented single-document removal: pending jobs are cancelled, the reason is stored, and the
        // original file, version history and citations stay for the retention rules.
        await ChangeKnowledgeAsync(a, d, "remove", reason);
    }
}
