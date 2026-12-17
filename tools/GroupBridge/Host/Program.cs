using System.IO.Pipes;
using System.Text.Json;
using WSNexus;

if(args.FirstOrDefault()!="chrome-extension://fdekpdccnepdjckffhgilmnlldookhlb/")return 64;
using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
var stop=deadline.Token;
byte[] reply;
try
{
    var request=await GroupPipeProtocol.Read(Console.OpenStandardInput(),stop);
    using var pipe=new NamedPipeClientStream(".",GroupPipeProtocol.PipeName,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
    await pipe.ConnectAsync(1200,stop);
    await GroupPipeProtocol.Send(pipe,request,stop);
    reply=await GroupPipeProtocol.Read(pipe,stop);
}
catch(Exception ex) when(ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
{
    reply=JsonSerializer.SerializeToUtf8Bytes(new {state="offline"});
}
await GroupPipeProtocol.Send(Console.OpenStandardOutput(),reply,CancellationToken.None);
return 0;
