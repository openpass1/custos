namespace Custos.Core.Remote;

/// <summary>Local parser protocol. All lengths are little-endian Int32, including byte strings.
/// The child describes member boundaries only. File data and restoration headers stay in the parent.</summary>
internal static class ParserWire
{
    // Windows capability SID for "lpacCom" (DeriveCapabilitySidsFromName).
    // The Native AOT finalizer thread must initialize a COM apartment before Main.
    internal const string WindowsCom = "S-1-15-3-1024-2405443489-874036122-4286035555-1823921565-1746547431-2453885448-3625952902-991631256";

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
