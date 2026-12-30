using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Custos.Core;

namespace Custos.Service.Platform;

/// <summary>
/// Protects the stored passwords on macOS, as DPAPI does on Windows (section 3.3): AES-256-GCM with a key of this Mac
/// that lies in the System keychain (<c>/Library/Keychains/System.keychain</c>, item «CUSTOS» of service
/// <see cref="CustosInfo.MacServiceLabel"/>). Earlier installations with a private file key keep using that file.
/// Only a service running without a System keychain by design (tests or a non-root process) creates a file key.
/// </summary>
internal sealed partial class KeychainProtector : UnixSecretProtector
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string Account = "credentials-key";
    private const int ErrItemNotFound = -25300;

    private static readonly KeyStore MachineKey = new(DataFolders.Config,
        OperatingSystem.IsMacOS() && Native.IsRoot ? new Keychain(CustosInfo.MacServiceLabel) : null);

    public KeychainProtector() : base(MachineKey) { }

    internal static bool HasCurrentFileKey() => MachineKey.HasCurrentFileKey();

    internal KeychainProtector(string directory, IKeychain? keychain) : base(new KeyStore(directory, keychain)) { }

    /// <summary>Generic passwords of the System keychain (the default keychain of root).</summary>
    internal sealed partial class Keychain(string service) : IKeychain
    {
        public byte[]? Find()
        {
            IntPtr serviceText = CoreFoundation.String(service);
            IntPtr accountText = CoreFoundation.String(Account);
            IntPtr query = CoreFoundation.Dictionary(
                (Constant("kSecClass"), Constant("kSecClassGenericPassword")),
                (Constant("kSecAttrService"), serviceText),
                (Constant("kSecAttrAccount"), accountText),
                (Constant("kSecReturnData"), CoreFoundation.True),
                (Constant("kSecMatchLimit"), Constant("kSecMatchLimitOne")));
            IntPtr result = IntPtr.Zero;
            try
            {
                int status;
                unsafe
                {
                    status = SecItemCopyMatching(query, &result);
                }

                if (status == ErrItemNotFound)
                {
                    return null;
                }

                if (status != 0 || result == IntPtr.Zero)
                {
                    throw new CryptographicException($"SecItemCopyMatching: {status}");
                }

                return CoreFoundation.Bytes(result);
            }
            finally
            {
                CoreFoundation.Release(result);
                CoreFoundation.Release(query);
                CoreFoundation.Release(serviceText);
                CoreFoundation.Release(accountText);
            }
        }

        public void Add(byte[] key)
        {
            IntPtr serviceText = CoreFoundation.String(service);
            IntPtr accountText = CoreFoundation.String(Account);
            IntPtr label = CoreFoundation.String("CUSTOS");
            IntPtr data = CoreFoundation.Data(key);
            IntPtr item = CoreFoundation.Dictionary(
                (Constant("kSecClass"), Constant("kSecClassGenericPassword")),
                (Constant("kSecAttrService"), serviceText),
                (Constant("kSecAttrAccount"), accountText),
                (Constant("kSecAttrLabel"), label),
                (Constant("kSecValueData"), data));
            try
            {
                int status;
                unsafe
                {
                    status = SecItemAdd(item, null);
                }

                if (status != 0)
                {
                    throw new CryptographicException($"SecItemAdd: {status}");
                }
            }
            finally
            {
                foreach (IntPtr value in new[] { item, serviceText, accountText, label, data })
                {
                    CoreFoundation.Release(value);
                }
            }
        }

        internal void Delete()
        {
            IntPtr serviceText = CoreFoundation.String(service);
            IntPtr accountText = CoreFoundation.String(Account);
            IntPtr query = CoreFoundation.Dictionary(
                (Constant("kSecClass"), Constant("kSecClassGenericPassword")),
                (Constant("kSecAttrService"), serviceText),
                (Constant("kSecAttrAccount"), accountText));
            try
            {
                _ = SecItemDelete(query);
            }
            finally
            {
                CoreFoundation.Release(query);
                CoreFoundation.Release(serviceText);
                CoreFoundation.Release(accountText);
            }
        }

        private static IntPtr Constant(string name) => CoreFoundation.Constant(Security, name);

        [LibraryImport(Security)]
        private static unsafe partial int SecItemCopyMatching(IntPtr query, IntPtr* result);

        [LibraryImport(Security)]
        private static unsafe partial int SecItemAdd(IntPtr attributes, IntPtr* result);

        [LibraryImport(Security)]
        private static partial int SecItemDelete(IntPtr query);
    }
}
