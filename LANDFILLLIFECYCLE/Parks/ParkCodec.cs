using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace LandfillParks514 {
 internal static class ParkCodec {
    const int Limit=16*1024*1024;
    internal static byte[] Pack(string s){
        byte[] raw=Encoding.UTF8.GetBytes(s);
        if(raw.Length>Limit)throw new InvalidDataException("Park survey too large");
        using var stream=new MemoryStream();
        using(var zip=new GZipStream(stream,CompressionLevel.Fastest,true))zip.Write(raw,0,raw.Length);
        if(stream.Length>ParkSafety.MaxDraft)throw new InvalidDataException("Park archive too large");
        return stream.ToArray();
    }
    internal static string Unpack(byte[] bytes){
        if(bytes.Length>ParkSafety.MaxDraft)throw new InvalidDataException("Invalid length");
        using var stream=new MemoryStream(bytes);
        using var zip=new GZipStream(stream,CompressionMode.Decompress);
        using var result=new MemoryStream();
        var block=new byte[8192];
        int n;
        while((n=zip.Read(block,0,block.Length))>0){
            if(result.Length+n>Limit)throw new InvalidDataException("Park archive limit");
            result.Write(block,0,n);
        }
        if(result.Length==0||bytes.Length<18||BitConverter.ToUInt32(bytes,bytes.Length-4)!=result.Length)
            throw new InvalidDataException("Truncated survey");
        return new UTF8Encoding(false,true).GetString(result.ToArray());
    }
 }
}
