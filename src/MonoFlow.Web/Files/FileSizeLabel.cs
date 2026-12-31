namespace MonoFlow.Web;
public static class FileSizeLabel
{
 public static string Format(long size)=>size>=1048576?$"{size/1048576m:0.##} MB":size>=1024?$"{size/1024m:0.##} KB":$"{size} B";
}
