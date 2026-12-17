using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace WSNexus;

internal static class GroupPipeProtocol
{
    internal static string PipeName {get {using var identity=WindowsIdentity.GetCurrent();return "WSNexus.GroupCatalog."+identity.User!.Value;}}
    internal static async Task<byte[]> Read(Stream stream,CancellationToken stop)
    {
        byte[] header=new byte[4];
        await stream.ReadExactlyAsync(header,stop);
        int length=BinaryPrimitives.ReadInt32LittleEndian(header);
        if(length is <2 or >2048)throw new InvalidDataException("Invalid group directory frame");
        byte[] body=new byte[length];
        await stream.ReadExactlyAsync(body,stop);
        return body;
    }
    internal static async Task Send(Stream stream,byte[] body,CancellationToken stop)
    {
        byte[] header=new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header,body.Length);
        await stream.WriteAsync(header,stop);
        await stream.WriteAsync(body,stop);
        await stream.FlushAsync(stop);
    }
}
