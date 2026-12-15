namespace Custos.Core.Remote;

/// <summary>Experimental full file transfer. The final zero-length frame means that the view has been released.</summary>
internal static class SnapshotWire
{
    internal const string Command = "snapshot-v2";
    internal const int BlockLimit = 64 * 1024;
    internal static ReadOnlySpan<byte> Magic => "CUSTOS-SNAPSHOT-2\n"u8;
}
