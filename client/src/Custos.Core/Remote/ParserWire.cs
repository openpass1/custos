namespace Custos.Core.Remote;

/// <summary>Local parser protocol. All lengths are little-endian Int32, including byte strings.
/// The child describes member boundaries only. File data and restoration headers stay in the parent.</summary>
internal static class ParserWire
{
    internal const int Version = 0x43535031;
    internal const int Block = 64 * 1024;
    internal const int MaxHeader = 1024 * 1024 + 2 * 512;
    internal const int MaxName = 4096;
    internal const int MaxOwner = 256;
    internal const byte Member = 1;
    internal const byte More = 2;
    internal const byte Ended = 3;
    internal const byte Done = 4;
    internal const byte Invalid = 5;
}
