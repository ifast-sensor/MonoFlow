namespace MonoFlow.Domain;
// Byte buffers are needed only by parsers/renderers, never persisted in business tables.
public interface IStoredFileContent
{
 Guid FileId{get;set;}
 byte[] Data{get;set;}
}
