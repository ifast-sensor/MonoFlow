namespace MonoFlow.Web;
public static class KnowledgeUi
{
 public static string PreviewKind(string name)=>Path.GetExtension(name).ToLowerInvariant() switch{".pdf"=>"pdf",".docx"=>"docx",".xlsx"=>"xlsx",".md"=>"markdown",".txt"=>"text",".png" or ".jpg" or ".jpeg"=>"image",_=>""};
 public static string Visibility(string value)=>value switch{"private"=>"仅自己","shared"=>"内部共享","customer"=>"客户可用",_=>"未知范围"};
 public static bool Processing(MonoFlow.Domain.KnowledgeDocument d)=>d.Status is "queued" or "extracting"||d.IndexStatus is "queued" or "indexing";
 public static string Status(string s,string index="",string error="")=>s switch
 {
  "failed" when error=="ocr_review"=>"OCR 待校对",
  "failed" when error=="pdf_requires_ocr"=>"需要 OCR",
  "failed" when error=="pdf_visual_review"=>"需要重新提取",
  "failed"=>"提取失败",
  "extracted" when error=="ocr_review"=>index switch{"ready"=>"正文可检索 · 部分页待校对","indexing"=>"正在分块索引 · 部分页待校对",_=>"已提取 · 部分页待校对"},
  "extracted" when index.Length>0=>index switch{"ready"=>"正文可检索","indexing"=>"正在分块索引","failed"=>"索引失败","cancelled"=>"索引已取消",_=>"等待分块索引"},
  "extracted"=>"已提取 · 待索引",
  "queued"=>"等待提取","extracting"=>"正在提取","cancelled"=>"已取消",_=>s
 };
 public static string Error(string s)=>s switch{"ocr_unavailable"=>"本地 OCR 模型未就绪或校验失败，请联系管理员配置后重试。","ocr_failed"=>"本地 OCR 识别失败，原件已保留，可重试或上传更清晰的版本。","ocr_review"=>"部分页面识别不清、未通过校对；已提取的正文可检索，待校对页暂不参与检索。可在校对页修订后重新索引。","image_invalid"=>"图片无法解码，请重新导出 PNG 或 JPG 文件。","image_too_large"=>"图片像素超过读取上限，请缩小后重试。","image_bytes_limit"=>"图片压缩后仍超过读取上限，请缩小后重试。","pdf_requires_ocr"=>"PDF 含扫描页，需要启用本地 OCR 后重新提取。","pdf_visual_review"=>"这个版本是旧规则按图示或表单直接拒绝的；请点“重试提取”，新版会按文字层提取，图示用预览原件核对。","pdf_encrypted"=>"PDF 已加密，请上传有权使用的未加密版本。","pdf_invalid"=>"PDF 结构损坏或无法读取，请重新导出后上传。","pdf_text_encoding"=>"PDF 文字编码无法可靠读取，请重新导出带文字层的版本。","pdf_timeout"=>"PDF 提取超时，原件已保留；请拆分文件后重试。","pdf_worker_unavailable"=>"PDF 提取进程不可用，请联系管理员。","unsupported_structure"=>"文件含宏、嵌入对象或外部连接，请另存为普通文档后重试。","empty_text"=>"文件没有可提取正文。","extraction_limit"=>"正文或结构超过当前提取上限，请拆分文件。","hash_mismatch"=>"原件完整性校验失败，请联系管理员。","lease_expired"=>"处理多次中断，可重试提取。",_=>"文件提取失败，请检查格式或上传整理后的新版本。"};
}
