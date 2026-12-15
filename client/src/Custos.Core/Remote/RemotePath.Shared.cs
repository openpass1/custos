using System.Text;

namespace Custos.Core.Remote;

public static partial class RemotePath
{
    private static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    /// <summary>A key that keeps every path apart: the path itself, or for a name that is not UTF-8 "\0" + base64.</summary>
    public static string Key(ReadOnlySpan<byte> path) => TryUtf8(path, out string? text) ? text : "\0" + Convert.ToBase64String(path);

    public static bool TryUtf8(ReadOnlySpan<byte> bytes, out string text)
    {
        try
        {
            text = Strict.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = string.Empty;
            return false;
        }
    }

    /// <summary>Unix time in seconds with a fraction ("1731312345.1234567890") → ticks since 1970.</summary>
    public static long ParseUnixTicks(ReadOnlySpan<byte> text)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        bool negative = text[0] == '-';
        if (negative)
        {
            text = text[1..];
        }

        int dot = text.IndexOf((byte)'.');
        var whole = dot < 0 ? text : text[..dot];
        long seconds = 0;
        foreach (byte b in whole)
        {
            if (b is < (byte)'0' or > (byte)'9')
            {
                throw new FormatException("Not a time: " + Encoding.ASCII.GetString(text));
            }

            seconds = checked((seconds * 10) + (b - '0'));
        }

        long fraction = 0;
        if (dot >= 0)
        {
            var digits = text[(dot + 1)..];
            for (int i = 0; i < 7; i++)
            {
                int digit = i < digits.Length && digits[i] is >= (byte)'0' and <= (byte)'9' ? digits[i] - '0' : 0;
                fraction = (fraction * 10) + digit;
            }
        }

        long ticks = checked((seconds * TimeSpan.TicksPerSecond) + fraction);
        return negative ? -ticks : ticks;
    }
}
