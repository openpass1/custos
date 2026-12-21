using Custos.Core.Monitor;

namespace Custos.Core.Tests;

public sealed class WorkspaceInputsTests
{
    [Fact]
    public void Unsafe_or_protected_paths_are_rejected_for_all_workspace_uses()
    {
        foreach (string? path in new string?[]
        {
            null, "", "/", "relative", "/srv/", "/srv//data", "/srv/./data", "/srv/../data", "/srv\\data",
            "/srv/ data", "/srv/data /child", "/srv/a\nb", "/srv/\u202e", "/srv/\ufffd", "/srv/\ud800",
            "/boot", "/dev", "/etc", "/etc/dovecot-old", "/proc", "/root", "/run", "/sys",
            "/opt/custos/bin", "/var/lib/custos", "/var/log/custos/agent", CustosInfo.DataDirectory, CustosInfo.LogsDirectory,
        })
        {
            Assert.False(WorkspaceInputs.ValidPath(path), path);
            Assert.False(WorkspaceInputs.ValidApplicationRoot(path), path);
            Assert.False(WorkspaceInputs.ValidApplicationPath(path), path);
        }
    }

    [Theory]
    [InlineData("/srv/Сайт компании", true, true, true)]
    [InlineData("/var/lib/custos-old", true, true, true)]
    [InlineData("/srv/{task}", true, false, true)]
    [InlineData("/srv/%HOME%", true, false, true)]
    [InlineData("/etc/dovecot", false, true, true)]
    [InlineData("/etc/dovecot/conf.d", false, false, true)]
    [InlineData("/etc/dovecot/../passwd", false, false, false)]
    public void Storage_roots_application_roots_and_application_reads_have_distinct_limits(
        string path, bool storage, bool applicationRoot, bool applicationPath)
    {
        Assert.Equal(storage, WorkspaceInputs.ValidPath(path));
        Assert.Equal(applicationRoot, WorkspaceInputs.ValidApplicationRoot(path));
        Assert.Equal(applicationPath, WorkspaceInputs.ValidApplicationPath(path));
    }

    [Fact]
    public void Paths_are_bounded_by_depth_and_utf8_bytes_per_component_and_in_total()
    {
        string segment = "/" + new string('я', 127) + "x";
        string full = string.Concat(Enumerable.Repeat(segment, 4));
        Assert.True(WorkspaceInputs.ValidPath(full));
        Assert.False(WorkspaceInputs.ValidPath(full + "/x"));
        Assert.False(WorkspaceInputs.ValidPath(segment + "x"));
        string deep = string.Concat(Enumerable.Repeat("/x", 64));
        Assert.True(WorkspaceInputs.ValidPath(deep));
        Assert.False(WorkspaceInputs.ValidPath(deep + "/x"));
    }

    [Theory]
    [InlineData("/srv", "/srv", true)]
    [InlineData("/srv", "/srv/data/sub", true)]
    [InlineData("/srv", "/srv-old", false)]
    [InlineData("/srv", "/Srv/data", false)]
    [InlineData("/srv/one", "/srv/two", false)]
    public void Overlap_checks_whole_path_components_in_both_directions(string a, string b, bool overlap)
    {
        Assert.Equal(overlap, WorkspaceInputs.Overlap(a, b));
        Assert.Equal(overlap, WorkspaceInputs.Overlap(b, a));
    }

    [Fact]
    public void Selectors_preserve_exact_names_and_canonicalize_only_valid_ids()
    {
        const string id = "12345678-9abc-4def-bcde-123456789abc";
        Assert.Equal(id, WorkspaceInputs.ApplicationSelector(id.ToUpperInvariant()));
        Assert.Equal("Сайт компании", WorkspaceInputs.ApplicationSelector("Сайт компании"));
        string name = new('я', 80);
        Assert.Equal(name, WorkspaceInputs.ApplicationSelector(name));
        foreach (string? invalid in new string?[]
        {
            null, "", " name", "name ", "a\nb", "-option", "a\u202eb", "\ufffd", "\ud800", name + "x",
            Guid.Empty.ToString("D"), Guid.Parse(id).ToString("N"), "{" + id + "}", "aaaaaaaa-bbbb-cccc-dddd-not-an-id",
        })
        {
            Assert.Null(WorkspaceInputs.ApplicationSelector(invalid));
        }
    }
}
