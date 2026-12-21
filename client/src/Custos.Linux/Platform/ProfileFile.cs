namespace Custos.Linux.Profiles;

internal static class ProfileFile
{
    // The caller owns the stream, which may also be the CLI's standard input.
    internal static byte[] Read(Stream input, int limit)
    {
        // One extra byte detects overflow without draining an unbounded pipe.
        byte[] bytes = new byte[limit + 1];
        int count = input.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        if (count > limit)
        {
            throw new ProfileException(limit == ProfileReader.MaxBytes ? "too_large" : "package_too_large");
        }
        return bytes[..count];
    }
}
