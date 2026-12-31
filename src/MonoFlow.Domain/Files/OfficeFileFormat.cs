namespace MonoFlow.Domain;
public static class OfficeFileFormat
{
 public static string? FromContentType(string contentType)=>contentType switch
 {
  "application/vnd.openxmlformats-officedocument.wordprocessingml.document"=>"docx",
  "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"=>"xlsx",
  _=>null
 };
 public static string Label(string format)=>format switch {"docx"=>"Word (.docx)","xlsx"=>"Excel (.xlsx)",_=>format};
}
