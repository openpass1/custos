namespace Custos.Core;

// The isolated parser shares the decoder but has no localization resources or text channel.
internal static class Messages
{
    internal const string RemoteTarDamaged = "invalid";
    internal const string RemoteTarCut = "cut";
    internal static string Format(string reason, long _) => reason;
}
