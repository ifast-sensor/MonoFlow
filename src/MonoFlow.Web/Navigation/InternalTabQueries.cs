using MonoFlow.Application;

namespace MonoFlow.Web;

public sealed class InboxTabQuery : ListQuery
{
    public bool History { get; set; }
}

public sealed class KnowledgeLibraryQuery : KnowledgeQuery
{
    public string Mode { get; set; } = "metadata";
    public bool Searched { get; set; }
}

public sealed class ProductDocumentsTabQuery : ListQuery
{
    public string Mode { get; set; } = "linked";
}

public sealed class AuditTabQuery : AuditQuery
{
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
}
