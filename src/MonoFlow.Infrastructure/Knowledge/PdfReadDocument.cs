using UglyToad.PdfPig;

namespace MonoFlow.Infrastructure;

internal static class PdfReadDocument
{
 public static PdfDocument Open(byte[] source,out byte[] readBytes)
 {
  readBytes=source;
  if(HasVersionComment(source)){
   // Split the version and scanner comment in a private copy, keeping all object offsets intact.
   readBytes=(byte[])source.Clone();
   readBytes[8]=(byte)'\n';
   readBytes[9]=(byte)'%';
  }
  return PdfDocument.Open(readBytes,new ParsingOptions{UseLenientParsing=false,SkipMissingFonts=false,MaxStackDepth=100});
 }

 static bool HasVersionComment(ReadOnlySpan<byte> source)
 {
  if(source.Length<11||source[8]!=' '||!source.StartsWith("%PDF-"u8))return false;
  var version=source.Slice(5,3);
  if(!version.SequenceEqual("2.0"u8)&&!(version.StartsWith("1."u8)&&version[2] is >= (byte)'0' and <= (byte)'7'))return false;
  var suffix=source[9..];
  var end=suffix.IndexOfAny((byte)'\r',(byte)'\n');
  return end>0&&suffix[..end].IndexOfAnyExceptInRange((byte)' ',(byte)'~')<0;
 }
}
