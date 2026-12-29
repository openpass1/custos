using System.Security.Cryptography;
using Custos.Core.Agent;
using Custos.Core.Model;
using Custos.Core.Monitor;
using Custos.Service.Platform;

namespace Custos.Mac.Tests;

public sealed class KeychainProtectorTests
{
    private readonly string _directory = TestPlace.NewFolder("keychain");
    private string KeyFile => Path.Combine(_directory, "credentials.key");

    [Fact]
    public void The_update_probe_does_not_read_export_or_fall_back_from_a_keychain_item()
    {
        var chain = new TestKeychain { Item = OldKey };
        var store = new KeyStore(_directory, chain);
        Assert.False(store.HasCurrentFileKey());
        Assert.Equal(0, chain.Lookups);
        Assert.Equal(OldKey, store.GetForWrite());
        chain.Denied = true;
        Assert.False(store.HasCurrentFileKey());
        Assert.Empty(Directory.GetFileSystemEntries(_directory));

        // Even a manually staged copy of the test key cannot switch a running backend.
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllBytes(KeyFile, OldKey);
        File.SetUnixFileMode(KeyFile, UnixFileMode.UserRead);
        Assert.False(store.HasCurrentFileKey());
        Assert.Equal(1, chain.Lookups);
        Assert.Equal(0, chain.Adds);
    }

    [Fact]
    public void Updates_require_the_actual_private_file_still_used_by_the_running_service()
    {
        const UnixFileMode closed = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(_directory, closed);
        File.WriteAllBytes(KeyFile, OldKey);
        File.SetUnixFileMode(KeyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var chain = new TestKeychain { Denied = true };
        var store = new KeyStore(_directory, chain);
        Assert.False(store.HasCurrentFileKey()); // Not loaded yet.
        Assert.Equal(OldKey, store.GetForWrite());
        Assert.True(store.HasCurrentFileKey());
        File.WriteAllBytes(KeyFile, new byte[32]);
        Assert.False(store.HasCurrentFileKey());
        File.WriteAllBytes(KeyFile, [1]);
        Assert.False(store.HasCurrentFileKey());
        File.WriteAllBytes(KeyFile, OldKey);
        File.SetUnixFileMode(KeyFile, UnixFileMode.UserRead | UnixFileMode.GroupRead);
        Assert.False(store.HasCurrentFileKey());
        File.SetUnixFileMode(KeyFile, UnixFileMode.UserRead);
        Assert.True(store.HasCurrentFileKey());
        File.SetUnixFileMode(_directory, closed | UnixFileMode.OtherWrite);
        Assert.False(store.HasCurrentFileKey());
        File.SetUnixFileMode(_directory, closed);
        File.Move(KeyFile, KeyFile + ".old");
        Assert.False(store.HasCurrentFileKey());
        File.CreateSymbolicLink(KeyFile, KeyFile + ".old");
        Assert.False(store.HasCurrentFileKey());
        File.Delete(KeyFile);
        File.Move(KeyFile + ".old", KeyFile);
        Assert.True(store.HasCurrentFileKey());
        Assert.Equal(OldKey, store.GetForWrite());
        Assert.Equal(0, chain.Lookups);
        Assert.Equal(0, chain.Adds);
    }

    [Fact]
    public void Keychain_denial_then_retry_preserves_the_agent_identity_and_saved_archive_password()
    {
        var chain = new TestKeychain();
        var initial = new KeychainProtector(_directory, chain);
        var link = new LinkStore(_directory, initial);
        Assert.True(link.Load());
        link.Update(state => state.AgentId = "mac");
        var credentials = new ConfigStore(_directory, initial);
        credentials.Load();
        var saved = credentials.SaveCredential(new Credential { Kind = CredentialKinds.ArchivePassword, User = "Mac" }, "original");
        byte[] before = File.ReadAllBytes(Path.Combine(_directory, LinkStore.KeyFileName));

        chain.Denied = true;
        var restarted = new KeychainProtector(_directory, chain);
        var retry = new LinkStore(_directory, restarted);
        var loaded = new ConfigStore(_directory, restarted);
        loaded.Load();
        Assert.False(retry.Load());
        Assert.Throws<ConfigException>(() => loaded.GetPassword(saved.Id));
        Assert.Throws<ConfigException>(() => loaded.SaveCredential(saved, "replacement"));
        Assert.False(File.Exists(KeyFile));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_directory, LinkStore.KeyFileName)));

        chain.Denied = false;
        Assert.True(retry.Load());
        Assert.Equal(link.AgentPublicPem, retry.AgentPublicPem);
        Assert.Equal("mac", retry.Get().AgentId);
        Assert.Equal("original", loaded.GetPassword(saved.Id));
        Assert.Equal(1, chain.Adds);
    }

    // Independent CK1 fixture with key 00..1f, nonce 00..0b and the tag before the ciphertext.
    private static byte[] OldKey => Convert.FromHexString("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F");
    private static byte[] OldSecret => Convert.FromHexString(
        "434B31000102030405060708090A0B775888547174032E6DB642DFA737E8370A63B53B86AEF33BEC33F4E3D89F1D4DF3B7F44787142D18");

    [Fact]
    public void A_missing_item_on_read_does_not_initialize_either_store_and_can_be_retried()
    {
        var chain = new TestKeychain();
        var protector = new KeychainProtector(_directory, chain);
        Assert.Throws<CryptographicException>(() => protector.Unprotect(OldSecret));
        Assert.Throws<CryptographicException>(() => protector.Protect([1]));
        Assert.Equal(0, chain.Adds);
        Assert.Empty(Directory.GetFileSystemEntries(_directory));

        chain.Item = OldKey;
        Assert.Equal("Mac CK1 archive password"u8.ToArray(), protector.Unprotect(OldSecret));
    }

    [Theory]
    [InlineData("agent.key")]
    [InlineData("credentials.json.bak")]
    [InlineData("server.json")]
    public void First_write_after_an_upgrade_requires_the_existing_key(string file)
    {
        File.WriteAllText(Path.Combine(_directory, file), "old");
        var chain = new TestKeychain();
        var protector = new KeychainProtector(_directory, chain);
        Assert.Throws<CryptographicException>(() => protector.Protect([1]));
        Assert.False(File.Exists(KeyFile));
        Assert.Equal(0, chain.Adds);
    }

    [Fact]
    public void A_lookup_failure_on_a_first_write_is_not_a_missing_item()
    {
        var chain = new TestKeychain { Denied = true };
        var protector = new KeychainProtector(_directory, chain);
        Assert.Throws<CryptographicException>(() => protector.Protect([1]));
        Assert.Equal(0, chain.Adds);
        Assert.Empty(Directory.GetFileSystemEntries(_directory));
    }

    [Fact]
    public void A_failed_keychain_write_caches_nothing_and_creates_no_file()
    {
        File.WriteAllText(Path.Combine(_directory, "server-setup.json"), "{}");
        var chain = new TestKeychain { FailAdd = true };
        var protector = new KeychainProtector(_directory, chain);
        Assert.Throws<CryptographicException>(() => protector.Protect([1]));
        Assert.False(File.Exists(KeyFile));
        Assert.Null(chain.Item);

        chain.FailAdd = false;
        byte[] data = protector.Protect([1]);
        Assert.Equal(new byte[] { 1 }, new KeychainProtector(_directory, chain).Unprotect(data));
        Assert.Equal(2, chain.Adds);
        Assert.False(File.Exists(KeyFile));
    }

    [Fact]
    public void A_malformed_item_never_triggers_a_fallback()
    {
        var chain = new TestKeychain { Item = [1] };
        var protector = new KeychainProtector(_directory, chain);
        Assert.Throws<CryptographicException>(() => protector.Protect([1]));
        Assert.Equal(0, chain.Adds);
        Assert.False(File.Exists(KeyFile));
    }

    [Fact]
    public void The_wrong_key_of_the_correct_size_is_not_cached_or_used_for_writes()
    {
        var chain = new TestKeychain { Item = new byte[32] };
        var protector = new KeychainProtector(_directory, chain);
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(OldSecret));
        Assert.Throws<CryptographicException>(() => protector.Protect([1]));
        chain.Item = OldKey;
        Assert.Equal("Mac CK1 archive password"u8.ToArray(), protector.Unprotect(OldSecret));
        byte[] updated = protector.Protect([2]);
        Assert.Equal(new byte[] { 2 }, new KeychainProtector(_directory, chain).Unprotect(updated));
        Assert.Equal(0, chain.Adds);
    }

    [Fact]
    public void A_damaged_record_does_not_block_local_work_after_another_record_confirms_the_key()
    {
        var chain = new TestKeychain { Item = OldKey };
        var protector = new KeychainProtector(_directory, chain);
        byte[] damaged = OldSecret;
        damaged[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(damaged));
        Assert.Throws<CryptographicException>(() => protector.Protect([1]));
        Assert.Equal("Mac CK1 archive password"u8.ToArray(), protector.Unprotect(OldSecret));
        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(damaged));
        byte[] updated = protector.Protect([42]);
        Assert.Equal(new byte[] { 42 }, new KeychainProtector(_directory, chain).Unprotect(updated));
    }

    [Fact]
    public void A_dangling_file_key_link_is_not_a_missing_key()
    {
        File.CreateSymbolicLink(KeyFile, Path.Combine(_directory, "missing"));
        var chain = new TestKeychain { Item = OldKey };
        var protector = new KeychainProtector(_directory, chain);
        Assert.Throws<CryptographicException>(() => protector.Protect([1]));
        Assert.Equal(0, chain.Lookups);
        Assert.Equal(0, chain.Adds);
    }

    [Fact]
    public void A_damaged_file_cannot_change_backends_and_a_private_legacy_key_still_works()
    {
        var chain = new TestKeychain { Item = OldKey };
        var protector = new KeychainProtector(_directory, chain);
        File.WriteAllBytes(KeyFile, [1]);
        File.SetUnixFileMode(KeyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Throws<CryptographicException>(() => protector.Unprotect(OldSecret));
        Assert.Throws<CryptographicException>(() => protector.Protect([1]));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(KeyFile));

        File.WriteAllBytes(KeyFile, OldKey);
        File.SetUnixFileMode(KeyFile, UnixFileMode.UserRead);
        Assert.Equal("Mac CK1 archive password"u8.ToArray(), protector.Unprotect(OldSecret));
        Assert.Equal(0, chain.Lookups);
    }

    [Fact]
    public void Real_system_keychain_round_trip_uses_a_temporary_test_item()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS() && Native.IsRoot, "System keychain needs macOS and root.");
        var chain = new KeychainProtector.Keychain("org.custos.test." + Guid.NewGuid().ToString("N"));
        Assert.Null(chain.Find());
        try
        {
            byte[] data = new KeychainProtector(_directory, chain).Protect([42]);
            Assert.False(File.Exists(KeyFile));
            Assert.Equal(new byte[] { 42 }, new KeychainProtector(_directory, chain).Unprotect(data));
        }
        finally
        {
            chain.Delete();
        }
        Assert.Null(chain.Find());
    }

    private sealed class TestKeychain : IKeychain
    {
        internal byte[]? Item { get; set; }
        internal bool Denied { get; set; }
        internal bool FailAdd { get; set; }
        internal int Lookups { get; private set; }
        internal int Adds { get; private set; }

        public byte[]? Find()
        {
            Lookups++;
            return Denied ? throw new CryptographicException() : Item?.ToArray();
        }

        public void Add(byte[] key)
        {
            Adds++;
            if (FailAdd || Item is not null)
            {
                throw new CryptographicException();
            }
            Item = key.ToArray();
        }
    }
}
