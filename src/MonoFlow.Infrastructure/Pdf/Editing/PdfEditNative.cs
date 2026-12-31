using System.Runtime.InteropServices;
using MonoFlow.Application;
namespace MonoFlow.Infrastructure;

// 仅在独立 PDF 工作进程中使用，避免与网页预览的 PDFium 生命周期交叉。
[StructLayout(LayoutKind.Sequential)]
internal record struct PdfMatrix(float A,float B,float C,float D,float E,float F);
internal static class PdfEditNative
{
    [StructLayout(LayoutKind.Sequential)] public struct FileWrite { public int Version; public IntPtr Writer; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int WriteBlock(IntPtr self, IntPtr data, CULong size);
    public static PdfBounds Bounds(IntPtr obj) { if (FPDFPageObj_GetBounds(obj, out var l, out var b, out var r, out var t) == 0) throw new InvalidOperationException("Bounds failed"); return new(l, b, r, t); }
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDF_InitLibrary();
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDF_DestroyLibrary();
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern IntPtr FPDF_LoadDocument([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string? password);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDF_CloseDocument(IntPtr doc);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern IntPtr FPDF_LoadPage(IntPtr doc, int index);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDF_ClosePage(IntPtr page);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern float FPDF_GetPageWidthF(IntPtr page);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern float FPDF_GetPageHeightF(IntPtr page);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPage_CountObjects(IntPtr page);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern IntPtr FPDFPage_GetObject(IntPtr page, int index);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPageObj_GetType(IntPtr obj);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPageObj_GetBounds(IntPtr obj, out float left, out float bottom, out float right, out float top);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPageObj_GetMatrix(IntPtr obj, out PdfMatrix matrix);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFTextObj_GetFontSize(IntPtr obj, out float size);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern IntPtr FPDFText_LoadPage(IntPtr page);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDFText_ClosePage(IntPtr page);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern CULong FPDFTextObj_GetText(IntPtr obj, IntPtr page, [Out] byte[]? buffer, CULong length);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFText_SetText(IntPtr obj, byte[] text);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern IntPtr FPDFText_LoadCidType2Font(IntPtr doc, byte[] fontData, uint fontSize, [MarshalAs(UnmanagedType.LPUTF8Str)] string toUnicode, byte[] cidToGid, uint cidToGidSize);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDFFont_Close(IntPtr font);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern IntPtr FPDFPageObj_CreateTextObj(IntPtr doc, IntPtr font, float size);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPageObj_SetMatrix(IntPtr obj, ref PdfMatrix matrix);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPage_RemoveObject(IntPtr page, IntPtr obj);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDFPageObj_Destroy(IntPtr obj);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPage_InsertObjectAtIndex(IntPtr page, IntPtr obj, nuint index);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPage_GenerateContent(IntPtr page);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDF_SaveAsCopy(IntPtr doc, ref FileWrite writer, CULong flags);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr data, int stride);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, CULong color);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int x, int y, int width, int height, int rotation, int flags);

    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDF_GetPageCount(IntPtr doc);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDF_GetSecurityHandlerRevision(IntPtr doc);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDF_GetSignatureCount(IntPtr doc);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDF_GetFormType(IntPtr doc);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPage_GetAnnotCount(IntPtr page);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern IntPtr FPDFPage_GetAnnot(IntPtr page,int index);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFAnnot_GetSubtype(IntPtr annot);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern void FPDFPage_CloseAnnot(IntPtr annot);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPage_GetRotation(IntPtr page);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern IntPtr FPDF_CreateNewDocument();
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDF_ImportPagesByIndex(IntPtr destination,IntPtr source,int[] pages,CULong length,int index);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPageObj_GetFillColor(IntPtr obj,out uint red,out uint green,out uint blue,out uint alpha);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFPageObj_SetFillColor(IntPtr obj,uint red,uint green,uint blue,uint alpha);
    [DllImport("pdfium", CallingConvention=CallingConvention.Cdecl)] public static extern int FPDFTextObj_GetTextRenderMode(IntPtr obj);
}
