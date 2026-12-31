using System.Buffers.Binary;
using System.IO.Compression;
namespace MonoFlow.Domain;
public static class ImageContent
{
 public const int ProductMaximumBytes=FileUploadLimits.MaximumBytes;
 public const int MaximumEdge=6000;
 public const int MaximumPixels=20_000_000;
 // 会话附件只接受 PNG/JPEG；只有这两种栅格图允许内联到页面。
 public static bool IsInline(string? contentType)=>contentType is "image/png" or "image/jpeg";
    private static RuleViolation Invalid() => new("图片内容无效或格式不支持。请上传 JPEG 或非隔行 8 位 PNG。");
    private static void Dimensions(int width, int height)
    { if (width is < 1 or > MaximumEdge || height is < 1 or > MaximumEdge || (long)width * height > MaximumPixels) throw new RuleViolation("图片长宽不能超过 6000 像素，总像素不能超过 2000 万。"); }
    public static string Validate(byte[] data,int maximumBytes=10485760)
    {
        if (data.Length<24 || data.Length>maximumBytes) throw Invalid();
        if (data.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})) { Png(data,maximumBytes); return "image/png"; }
        if (data[0] == 0xff && data[1] == 0xd8) { Jpeg(data); return "image/jpeg"; }
        throw Invalid();
    }
    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        uint crc=0xffffffff;
        foreach(var b in bytes) { crc ^= b; for(var i=0;i<8;i++) crc=(crc>>1)^((crc&1)!=0?0xedb88320u:0u); }
        return ~crc;
    }
    private static void Png(byte[] data,int maximumBytes)
    {
        var position=8; var width=0;var height=0;var channels=0;var ended=false;using var compressed=new MemoryStream();
        while(position+12<=data.Length)
        {
            var length=BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position,4));
            if(length>maximumBytes || position+12L+length>data.Length)throw Invalid();
            var count=(int)length; var type=System.Text.Encoding.ASCII.GetString(data,position+4,4);
            if(Crc(data.AsSpan(position+4,count+4))!=BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position+8+count,4)))throw Invalid();
            if(position==8 && type!="IHDR")throw Invalid();
            if(type=="IHDR")
            {
                if(position!=8 || count!=13)throw Invalid();
                width=BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(position+8,4));height=BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(position+12,4));Dimensions(width,height);
                if(data[position+16]!=8 || data[position+18]!=0 || data[position+19]!=0 || data[position+20]!=0)throw Invalid();
                channels=data[position+17] switch{0=>1,2=>3,3=>1,4=>2,6=>4,_=>throw Invalid()};
            }
            if(type=="IDAT")compressed.Write(data,position+8,count);
            position+=count+12;
            if(type=="IEND") { if(count!=0 || position!=data.Length)throw Invalid(); ended=true;break; }
        }
        if(!ended || compressed.Length==0)throw Invalid();
        compressed.Position=0;
        try
        {
            using var zlib=new ZLibStream(compressed,CompressionMode.Decompress);var rowLength=checked(width*channels+1);var row=new byte[rowLength];
            for(var y=0;y<height;y++){zlib.ReadExactly(row);if(row[0]>4)throw Invalid();}
            if(zlib.ReadByte()!=-1)throw Invalid();
        }
        catch(IOException){throw Invalid();}
    }
    private static void Jpeg(byte[] data)
    {
        var p=2;var width=0;var height=0;var scan=false;var ended=false;
        while(p<data.Length)
        {
            if(data[p++]!=0xff)throw Invalid();while(p<data.Length && data[p]==0xff)p++;
            if(p>=data.Length)throw Invalid();var marker=data[p++];
            if(marker==0xd9){ended=true;break;}
            if(marker is 0x00 or 0xd8 || p+2>data.Length)throw Invalid();
            var length=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p,2));
            if(length<2 || p+length>data.Length)throw Invalid();
            if(marker is 0xc0 or 0xc1 or 0xc2)
            {
                if(length<8 || data[p+2]!=8)throw Invalid();height=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p+3,2));width=BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p+5,2));Dimensions(width,height);
            }
            p+=length;
            if(marker==0xda)
            {
                if(width==0)throw Invalid();scan=true;
                while(p<data.Length)
                {
                    if(data[p]!=0xff){p++;continue;}
                    if(p+1>=data.Length)throw Invalid();var next=data[p+1];
                    if(next==0 || next is >=0xd0 and <=0xd7){p+=2;continue;}
                    break;
                }
            }
        }
        // Exporters may append metadata after EOI. Stop at the parsed image end,
        // while keeping the complete upload subject to the byte-size limit.
        if(!ended || !scan || width==0 || height==0)throw Invalid();
    }
}
