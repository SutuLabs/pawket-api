using System.IO.Compression;

namespace WalletServer.Helpers;

public static class CompressionHelper
{
    public static byte[] CompressZlib(this byte[] input)
    {
        if (input.Length == 0) return input;

        using var result = new MemoryStream();
        using (var compressionStream = new ZLibStream(result, CompressionLevel.Optimal, leaveOpen: true))
        {
            compressionStream.Write(input);
        }
        return result.ToArray();
    }

    public static byte[] CompressGzip(this byte[] input)
    {
        using var result = new MemoryStream();
        using (var compressionStream = new GZipStream(result, CompressionLevel.Optimal, leaveOpen: true))
        {
            compressionStream.Write(input);
        }
        return result.ToArray();
    }
}
