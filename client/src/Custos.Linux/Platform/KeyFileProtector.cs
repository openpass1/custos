using System.Security.Cryptography;

namespace Custos.Service.Platform;

/// <summary>Linux uses a private credentials.key file for the service and its approved application plans.</summary>
internal sealed class KeyFileProtector : UnixSecretProtector
{
    private static readonly KeyStore MachineKey = new(DataFolders.Config);

    internal static string KeyFile => Path.Combine(DataFolders.Config, "credentials.key");

    public KeyFileProtector() : base(MachineKey) { }

    internal KeyFileProtector(string directory) : base(new KeyStore(directory)) { }

    internal static string SignPlan(byte[] payload) => Convert.ToHexString(HMACSHA256.HashData(
        HMACSHA256.HashData(MachineKey.GetForWrite(), "custos:application-approval:v1"u8), payload));
}
