using Custos.Core.Backup;
using Custos.Core.Destinations;

namespace Custos.Core.Tests;

public sealed class TemporaryCopyFileTests
{
    [Fact]
    public void The_destination_can_use_its_entire_component_limit()
    {
        if (CustosEdition.Wire is not null)
        {
            return;
        }

        using var root = new TempFolder();
        using var store = new LocalStore(root.Path);
        string destination = root.Combine(new string('a', 251) + ".pdf");
        using var output = store.BeginWrite(destination, BackupEngine.TempSuffix);
        output.Stream.WriteByte(42);
        Assert.Equal(root.Path, Path.GetDirectoryName(output.ReadPath));
        Assert.Equal(BackupEngine.TemporaryNameExample.Length, Path.GetFileName(output.ReadPath).Length);
        output.Commit();
        Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(destination));
        Assert.False(File.Exists(output.ReadPath));
    }

    [Fact]
    public void Parallel_writers_and_a_real_suffix_named_file_keep_their_own_contents()
    {
        if (CustosEdition.Wire is not null)
        {
            return;
        }

        using var root = new TempFolder();
        using var store = new LocalStore(root.Path);
        string destination = root.Combine("report");
        string other = destination + BackupEngine.TempSuffix;
        File.WriteAllText(other, "original");

        using var first = store.BeginWrite(destination, BackupEngine.TempSuffix);
        using var second = store.BeginWrite(destination, BackupEngine.TempSuffix);
        Assert.NotEqual(first.ReadPath, second.ReadPath);
        first.Stream.WriteByte(1);
        second.Stream.WriteByte(2);
        first.Abort();
        second.Commit();
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(destination));
        Assert.Equal("original", File.ReadAllText(other));
        Assert.False(File.Exists(first.ReadPath));
    }
}
