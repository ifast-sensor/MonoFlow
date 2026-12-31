using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record AttachmentUpload(AttachmentTarget Target,long Version,Guid Key,string Category,string Description,bool ContainsPrices,bool ContentChecked);
public sealed record AttachmentRemoval(Guid Id,long Version,Guid Key,string Reason);
public sealed record ReceiptAttachment(Guid ShipmentId,long Version,Guid Key,Guid FileId);
public partial interface IWorkspace
{
 Task<IReadOnlyList<DocumentAttachment>> AttachmentsAsync(Guid company,AttachmentTarget target,bool amounts);
 Task<DocumentAttachment?> AttachmentAsync(Guid company,Guid id,bool data=false);
 Task<Guid> AddAttachmentAsync(Actor actor,AttachmentTarget target,long version,DocumentAttachment file,Guid? stagedFileId=null);
 Task<Guid> ReplaceAttachmentWithFileAsync(Actor actor,DocumentAttachment before,DocumentAttachment after,long version,string reason,bool draft);
 Task RemoveAttachmentAsync(Actor actor,DocumentAttachment file,long version,string reason);
 Task LinkReceiptAsync(Actor actor,Guid shipment,Guid file);
 Task BumpAttachmentOwnerAsync(Actor actor,AttachmentTarget target,long version);
}
