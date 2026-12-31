using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed class RedirectedProcessTests
{
 [Theory]
 [InlineData(false)]
 [InlineData(true)]
 public async Task Child_pipes_close_before_gc_even_when_wait_is_cancelled(bool cancel)
 {
  var start=OperatingSystem.IsWindows()
   ?new ProcessStartInfo("cmd.exe"){ArgumentList={"/c","echo output && echo error 1>&2"}}
   :new ProcessStartInfo("/bin/sh"){ArgumentList={"-c",cancel?"exec sleep 30":"echo output; echo error >&2"}};
  SafeHandle stdout,stderr;
  await using(var child=RedirectedProcess.Start(start)!)
  {
   stdout=Handle(child.StandardOutput.BaseStream);
   stderr=Handle(child.StandardError.BaseStream);
   if(cancel)
    await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>child.ReadToEndAsync(new CancellationToken(true)));
   else{
    var (output,error)=await child.ReadToEndAsync(default);
    Assert.Equal("output",output.Trim());
    Assert.Equal("error",error.Trim());
   }
  }
  Assert.True(stdout.IsClosed);
  Assert.True(stderr.IsClosed);
 }

 static SafeHandle Handle(Stream stream)=>stream is PipeStream pipe
  ?pipe.SafePipeHandle:Assert.IsType<FileStream>(stream).SafeFileHandle;
}
