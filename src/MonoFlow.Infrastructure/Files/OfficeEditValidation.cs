using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

internal static class OfficeEditValidation
{
 // 沿用 SDK 校验，允许原件已有的小问题，但修改结果不能引入新的结构错误。
 public static HashSet<string> Errors(byte[] bytes,bool spreadsheet,CancellationToken token)
 {
  using var stream=new MemoryStream(bytes,false);
  using OpenXmlPackage package=spreadsheet?SpreadsheetDocument.Open(stream,false):WordprocessingDocument.Open(stream,false);
  if(package is WordprocessingDocument word&&word.MainDocumentPart?.Document.Body is null||package is SpreadsheetDocument excel&&excel.WorkbookPart?.Workbook is null)throw new RuleViolation("缺少 Office 文档主体。","invalid_structure");
  var errors=new HashSet<string>();var count=0;
  foreach(var error in new OpenXmlValidator{MaxNumberOfErrors=201}.Validate(package)){
   token.ThrowIfCancellationRequested();if(++count>200)throw new RuleViolation("文档结构问题过多，请另存为普通 Office 文件后重试。","invalid_structure");
   errors.Add(error.Id+"|"+error.Part?.Uri+"|"+error.Path?.XPath+"|"+error.Description);
  }
  return errors;
 }
}
