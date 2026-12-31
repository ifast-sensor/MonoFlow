namespace MonoFlow.Domain;
public sealed record AttachmentTarget(string Kind,Guid Id,Guid? VersionId=null);
public sealed class DocumentAttachment:IStoredFileContent
{public Guid FileId{get;set;}
 public Guid Id{get;set;}public Guid? ContractId{get;set;}public Guid? VersionId{get;set;}public Guid? ShipmentId{get;set;}public Guid? QuotationId{get;set;}public Guid? QuotationVersionId{get;set;}public Guid? OrderId{get;set;}
 public string Name{get;set;}="";public string Category{get;set;}="";public string Description{get;set;}="";public bool ContainsPrices{get;set;}
 public string ContentType{get;set;}="";public string Sha256{get;set;}="";public long Size{get;set;}public DateTime CreatedAt{get;set;}public string CreatedByName{get;set;}="";public byte[] Data{get;set;}=[];
 public DateTime? RemovedAt{get;set;}public string? RemovalReason{get;set;}public string? RemovedByName{get;set;}public bool Evidence{get;set;}
 public Guid? ReplacedById{get;set;}public string? ReplacementName{get;set;}public string? ReplacedByName{get;set;}public DateTime? ReplacedAt{get;set;}public string? ReplacementReason{get;set;}
 public string? PreviewFormat=>OfficeFileFormat.FromContentType(ContentType)??(ContentType switch{"application/pdf"=>"pdf","image/png" or "image/jpeg"=>"image",_=>null});
 public bool Previewable=>PreviewFormat is not null;
 public AttachmentTarget Target=>ContractId is Guid c?new("contract",c,VersionId):QuotationId is Guid q?new("quotation",q,QuotationVersionId):OrderId is Guid o?new("order",o):new("shipment",ShipmentId!.Value);
}
public static class AttachmentKinds
{
 public static string[] Uploadable(string kind,string status)=>kind=="contract"&&status=="archived"?["补充协议","其他"]:For(kind);
 public static string[] For(string kind)=>kind switch{"quotation"=>["询价资料","报价确认","其他"],"order"=>["客户采购单","订单确认函","其他"],"contract"=>["合同正文","签署件","补充协议","其他"],"shipment"=>["签字回单","物流凭证","交付照片","其他"],_=>throw new RuleViolation("不支持的附件单据类型。")};
}
