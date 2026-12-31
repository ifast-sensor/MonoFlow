namespace MonoFlow.Domain;
public sealed class KnowledgeDocument
{
 public string Filename{get;set;}="";public long Size{get;set;}public int? ActiveRevision{get;set;}
 public int ProgressPage{get;set;} public int ProgressTotal{get;set;} public string ErrorCode{get;set;}="";
 public Guid? PublishedVersionId{get;set;} public int? PublishedRevision{get;set;}
 public Guid? ActiveVersionId{get;set;} public string ScopeKind{get;set;}="unassigned"; public string IndexStatus{get;set;}=""; public List<KnowledgeProduct> Products{get;set;}=[];
 public Guid Id{get;set;} public Guid CompanyId{get;set;} public Guid OwnerId{get;set;} public string OwnerName{get;set;}=""; public string Title{get;set;}=""; public string Visibility{get;set;}="private"; public long Version{get;set;} public Guid LatestVersionId{get;set;} public DateTimeOffset UpdatedAt{get;set;} public string Status{get;set;}=""; public int Revision{get;set;} public DateTimeOffset? RemovedAt{get;set;}
}
public sealed class KnowledgeVersion:IStoredFileContent
{public DateTimeOffset? CleanedAt{get;set;}
public Guid FileId{get;set;}
 public string OriginJson{get;set;}="{}";
 public string IndexStatus{get;set;}="";
 public Guid Id{get;set;} public Guid DocumentId{get;set;} public Guid CompanyId{get;set;} public int Revision{get;set;} public string Name{get;set;}=""; public string ContentType{get;set;}=""; public long Size{get;set;} public string Sha256{get;set;}=""; public byte[] Data{get;set;}=[]; public string Status{get;set;}="queued"; public string SectionsJson{get;set;}="[]"; public string Extractor{get;set;}=""; public int ProgressPage{get;set;} public int ProgressTotal{get;set;} public string ErrorCode{get;set;}=""; public int Attempts{get;set;} public DateTimeOffset CreatedAt{get;set;}
}
public sealed record KnowledgeSection(string Location,string Text,string Context="",KnowledgeOcrPage? Ocr=null){public int? Page{get;init;}}
public sealed record KnowledgeOcrLine(string Text,double Confidence,int Left,int Top,int Right,int Bottom);
public sealed record KnowledgeOcrPage(string Model,int Width,int Height,int Rotation,bool NeedsReview,string Reason,IReadOnlyList<KnowledgeOcrLine> Lines);
public sealed record KnowledgeExtractionProgress(int Page,int Total);
public sealed record KnowledgeUpload(Guid DocumentId,long Version,Guid Key,string Title){public Guid? ProductId{get;init;}public string Visibility{get;init;}="private";}
public sealed record ProductKnowledgeLink(Guid ProductId,Guid DocumentId,long Version,Guid Key);
public sealed record KnowledgeAction(Guid Id,long Version,Guid Key,string Value="");
public sealed class KnowledgeJob:IStoredFileContent
{public Guid FileId{get;set;}
 public Guid RequestedBy{get;set;} public long Generation{get;set;} public string ExtractionProfile{get;set;}="";
 public Guid Id{get;set;} public Guid VersionId{get;set;} public Guid CompanyId{get;set;} public Guid Lease{get;set;} public string Name{get;set;}=""; public byte[] Data{get;set;}=[]; public string Sha256{get;set;}="";
}
public sealed record OfficeImageReference(int Index,string Location,string Format,bool CanRead);
public sealed record OfficeSheetReference(string Name,string Range,int Cells,bool Hidden);
public sealed record OfficeReadInfo(IReadOnlyList<OfficeSheetReference> Sheets,IReadOnlyList<OfficeImageReference> Images,IReadOnlyList<string> Warnings)
{
 public const string ExtractionProfile="office-content-v1";
 public bool HasUnreadContent{get;init;}
}
public sealed record KnowledgeExtraction(string Extractor,IReadOnlyList<KnowledgeSection> Sections,bool NeedsReview=false)
{
 public OfficeReadInfo? Office{get;init;}
}
public sealed record ConversationExtraction(string Profile,int TotalPages,int ReadPages,IReadOnlyList<KnowledgeSection> Sections,IReadOnlyList<int> ReviewPages,IReadOnlyList<ConversationPageFailure> FailedPages)
{
 public OfficeReadInfo? Office{get;init;}
 public IReadOnlyList<int> ReadPageNumbers{get;init;}=[];
 public string Extractor=>Profile;
 public bool IsComplete=>TotalPages>0&&ReadPages==TotalPages&&FailedPages.Count==0;
 public bool NeedsReview=>ReviewPages.Count>0||FailedPages.Count>0;
}
public sealed record ConversationPageFailure(int Page,string Reason);

public sealed record KnowledgeProduct(Guid Id,string Code,string Name);
public sealed record KnowledgeScope(Guid Id,long Version,Guid Key,string Kind,Guid[] Products);
public sealed class KnowledgeIndexJob
{
 public Guid RequestedBy{get;set;}
 public Guid Id{get;set;} public Guid CompanyId{get;set;} public Guid VersionId{get;set;} public Guid DocumentId{get;set;} public Guid Lease{get;set;} public string SectionsJson{get;set;}="[]";
}
public sealed class KnowledgeChunk
{
 public Guid Id{get;set;}=Guid.NewGuid();public Guid DocumentId{get;set;}public Guid VersionId{get;set;}public int Ordinal{get;set;}public string Title{get;set;}="";public string Filename{get;set;}="";public int Revision{get;set;}public string Location{get;set;}="";public string Body{get;set;}="";public string Sha256{get;set;}="";public string Rule{get;set;}="";public int TokenCount{get;set;}public bool Current{get;set;}
}
public sealed record KnowledgeReference(Guid ChunkId,Guid VersionId,string Title,int Revision,string Location,string Sha256);
public sealed record KnowledgeOrigin(string Kind,Guid ConversationId,Guid ProductId,long ProductVersion,IReadOnlyList<KnowledgeOriginSource> Sources);
public sealed record KnowledgeOriginSource(string Kind,Guid Id,string Name,string Location,string Sha256);

public sealed record KnowledgePageResult(int Page,int Total,IReadOnlyList<KnowledgeSection> Sections);
public sealed record KnowledgeSliceResult(int Total,int LastPage,bool NeedsReview);
public sealed record KnowledgePageCheckpoint(int Total,int Completed,bool NeedsReview=false);
public static class DocumentReadLimits{public const int ConversationSlicePages=4;}
