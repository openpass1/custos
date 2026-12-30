using Custos.Core.Backup;
using Custos.Core.Destinations;
using Custos.Core.Model;
using Custos.Core.Templates;
using Microsoft.Data.Sqlite;

namespace Custos.Core.Tests;

public sealed class TemplatePathsTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly string _root;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public TemplatePathsTests()
    {
        // The default macOS temporary directory can itself be below the /var symlink.
        _root = OperatingSystem.IsMacOS() ? UnixFileVolume.RealPath(_temp.Path) : _temp.Path;
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Checks_local_choices_without_reading_contents_creating_output_or_connecting_to_a_share()
    {
        string source = NewFile("orders", "readme.txt");
        string database = NewFile("data", "orders.sqlite");
        string destination = Path.Combine(_root, "orders-archive", "next");
        string existing = Directory.CreateDirectory(Path.Combine(_root, "second")).FullName;
        var task = new TaskDefinition
        {
            Sources =
            [
                new() { Path = Path.Combine(_root, "orders") + Path.DirectorySeparatorChar },
                new() { Path = source, Kind = SourceKinds.File },
                new() { Kind = SourceKinds.Unc, Path = @"\\example.invalid\docs", CredentialId = "share" },
            ],
            DbServers = [Sqlite(database), new() { Engine = DbEngines.Firebird, DatabasePath = "server-alias", BinDir = _root }],
            Destinations =
            [
                new() { Path = destination },
                new() { Path = existing },
                new() { Kind = DestinationKinds.Unc, Path = @"\\example.invalid\backup", CredentialId = "share" },
                new() { Kind = DestinationKinds.Sftp, Host = "example.invalid", Path = "remote" },
            ],
        };
        using var locked = File.Open(database, FileMode.Open, FileAccess.Read, FileShare.None);
        TemplatePaths.ValidateLocal(task, Token);
        Assert.False(Directory.Exists(Path.GetDirectoryName(destination)));
        Assert.Empty(Directory.GetFileSystemEntries(existing));
        Assert.Equal("unchanged", File.ReadAllText(source));
    }

    [Fact]
    public void Invalid_spelling_cannot_be_normalized_into_a_valid_local_binding()
    {
        foreach (string bad in new[]
        {
            "", "relative", @"\\example.invalid\share", "//example.invalid/share", @"\\?\C:\data",
            Path.Combine(_root, "a", "..", "b"), Path.Combine(_root, ".", "b"),
            Path.Combine(_root, "{task}"), Path.Combine(_root, "%TEMP%"), Path.Combine(_root, "a?b"),
            Path.Combine(_root, "a*b"), Path.Combine(_root, "a\nb"),
        })
        {
            Assert.False(TemplatePaths.IsLocal(bad));
            Invalid("invalid_source", new() { Sources = [new() { Path = bad }] });
            Invalid("invalid_database", new() { DbServers = [Sqlite(bad)] });
            Invalid("invalid_destination", new() { Destinations = [new() { Path = bad }] });
        }
        if (OperatingSystem.IsWindows())
        {
            foreach (string part in new[] { "NUL.txt", "a.txt:stream", ".. ", "trailing." })
            {
                Assert.False(TemplatePaths.IsLocal(Path.Combine(_root, part)));
            }
        }
    }

    [Fact]
    public void File_and_folder_slots_cannot_be_exchanged_or_replaced_after_preview()
    {
        string file = NewFile("private", "invoice");
        string folder = Path.GetDirectoryName(file)!;
        string missing = Path.Combine(_root, "missing");
        var task = new TaskDefinition { Sources = [new() { Path = file, Kind = SourceKinds.File }] };
        TemplatePaths.ValidateLocal(task, Token);
        Invalid("invalid_source", new() { Sources = [new() { Path = file }] });
        Invalid("invalid_source", new() { Sources = [new() { Path = missing }] });
        Invalid("invalid_source", new() { Sources = [new() { Path = file + Path.DirectorySeparatorChar, Kind = SourceKinds.File }] });
        Invalid("invalid_database", new() { DbServers = [Sqlite(folder)] });
        Invalid("invalid_database", new() { DbServers = [Sqlite(missing)] });
        Invalid("invalid_destination", new() { Destinations = [new() { Path = file }] });
        Invalid("invalid_destination", new() { Destinations = [new() { Path = Path.Combine(file, "nested", "missing") }] });
        File.Delete(file);
        Invalid("invalid_source", task);
        Directory.CreateDirectory(file);
        Invalid("invalid_source", task);
        if (OperatingSystem.IsLinux())
        {
            Invalid("invalid_source", new() { Sources = [new() { Kind = SourceKinds.File, Path = "/dev/null" }] });
            Invalid("invalid_database", new() { DbServers = [Sqlite("/dev/null")] });
        }
    }

    [Fact]
    public void Links_and_dangling_links_cannot_change_the_selected_root_or_any_parent()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symbolic links needs special privileges on Windows.");
        string file = NewFile("data", "orders.db");
        string alias = Path.Combine(_root, "alias");
        string link = Path.Combine(_root, "orders-link");
        string dangling = Path.Combine(_root, "dangling");
        Directory.CreateSymbolicLink(alias, Path.GetDirectoryName(file)!);
        File.CreateSymbolicLink(link, file);
        Directory.CreateSymbolicLink(dangling, Path.Combine(_root, "absent"));
        Invalid("invalid_source", new() { Sources = [new() { Path = alias }] });
        foreach (string path in new[] { link, Path.Combine(alias, "orders.db"), dangling })
        {
            Invalid("invalid_source", new() { Sources = [new() { Path = path, Kind = SourceKinds.File }] });
            Invalid("invalid_database", new() { DbServers = [Sqlite(path)] });
        }
        foreach (string path in new[] { alias, dangling, Path.Combine(alias, "new"), Path.Combine(dangling, "new") })
        {
            Invalid("invalid_destination", new() { Destinations = [new() { Path = path }] });
        }
        Assert.False(Directory.Exists(Path.Combine(_root, "data", "new")));
    }

    [Fact]
    public void No_destination_may_contain_or_be_inside_a_local_input()
    {
        string file = NewFile("data", "orders.db");
        string folder = Path.GetDirectoryName(file)!;
        foreach (string path in new[] { _root, folder, Path.Combine(folder, "new", "nested") })
        {
            Invalid("invalid_destination", new()
            {
                Sources = [new() { Path = folder }],
                Destinations = [new() { Path = Path.Combine(_root, "other") }, new() { Path = path }],
            });
        }
        Invalid("invalid_destination", new()
        {
            Sources = [new() { Path = file, Kind = SourceKinds.File }], Destinations = [new() { Path = folder }],
        });
        Invalid("invalid_destination", new() { DbServers = [Sqlite(file)], Destinations = [new() { Path = folder }] });
        Assert.False(Directory.Exists(Path.Combine(folder, "new")));
    }

    [Theory]
    [InlineData(true, "", "", "", true)]
    [InlineData(true, "sub/data/*.db", "", "", true)]
    [InlineData(true, "*.pdf", "", "", false)]
    [InlineData(true, "", "sub/data/*.db", "", false)]
    [InlineData(true, "", "", "sub", false)]
    [InlineData(true, "", "", "sub/data", false)]
    [InlineData(false, "", "", "", false)]
    public void SQLite_overlap_matches_the_actual_filtered_folder_scan(
        bool recursive, string include, string exclude, string skipFolder, bool selected)
    {
        string file = NewFile(Path.Combine("docs", "sub", "data"), "orders.db");
        var source = new TaskSource { Path = Path.Combine(_root, "docs"), Recursive = recursive };
        var task = new TaskDefinition
        {
            Sources = [source], DbServers = [Sqlite(file)],
            Filters = new()
            {
                Include = include.Length == 0 ? [] : [include], Exclude = exclude.Length == 0 ? [] : [exclude],
                ExcludeDirs = skipFolder.Length == 0 ? [] : [skipFolder],
            },
        };
        var scan = SourceScanner.Scan(source, 0, source.Path, new FileFilter(task.Filters), (_, _) => Assert.Fail(), Token);
        Assert.Equal(selected, scan.Files.Count != 0);
        if (selected)
        {
            Invalid("invalid_database", task);
        }
        else
        {
            TemplatePaths.ValidateLocal(task, Token);
        }
    }

    [Fact]
    public void Nonrecursive_includes_direct_children_and_masks_do_not_hide_explicit_file_sources()
    {
        string file = NewFile("docs", "orders.db");
        var task = new TaskDefinition
        {
            Sources = [new() { Path = Path.GetDirectoryName(file)!, Recursive = false }],
            DbServers = [Sqlite(file)],
        };
        Invalid("invalid_database", task);
        task.Filters.Exclude = ["*.db"];
        TemplatePaths.ValidateLocal(task, Token);
        task.Sources.Add(new TaskSource { Kind = SourceKinds.File, Path = file });
        Invalid("invalid_database", task);
    }

    [Fact]
    public void Local_outputs_must_be_distinct_paths_even_before_the_folders_exist()
    {
        string first = Path.Combine(_root, "one");
        var task = new TaskDefinition
        {
            Destinations = [new() { Path = first }, new() { Path = Path.Combine(_root, "two") }],
        };
        TemplatePaths.ValidateLocal(task, Token);
        task.Destinations[1].Path = first + Path.DirectorySeparatorChar;
        Invalid("invalid_destination", task);
        Assert.False(Directory.Exists(first));
        Directory.CreateDirectory(first);
        Invalid("invalid_destination", task);
        if (OperatingSystem.IsWindows())
        {
            task.Destinations[1].Path = Path.Combine(_root, "ONE");
            Invalid("invalid_destination", task);
        }
    }

    [Fact]
    public void Share_checks_use_component_boundaries_and_never_resolve_the_server()
    {
        var task = new TaskDefinition
        {
            Sources = [new() { Kind = SourceKinds.Unc, Path = @"\\example.invalid\team\orders\", CredentialId = "read" }],
            Destinations =
            [
                new() { Kind = DestinationKinds.Unc, Path = "//example.invalid/team/orders-archive", CredentialId = "store" },
                new() { Kind = DestinationKinds.Unc, Path = "//example.invalid/team/other", CredentialId = "second" },
            ],
        };
        TemplatePaths.ValidateLocal(task, Token);
        foreach (string conflict in new[]
        {
            "//EXAMPLE.invalid/TEAM/Orders", @"\\example.invalid\team", "//example.invalid/team/orders/nightly/",
            @"\\EXAMPLE.INVALID\team\ORDERS-ARCHIVE\", "//example.invalid/team/orders-archive//",
        })
        {
            task.Destinations[1].Path = conflict;
            Invalid("invalid_destination", task);
        }
    }

    [Fact]
    public void A_live_database_cannot_supply_its_WAL_or_shared_memory_as_ordinary_files()
    {
        string root = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;
        string path = Path.Combine(root, "orders.db");
        var task = new TaskDefinition { Sources = [new() { Path = root }], DbServers = [Sqlite(path)] };
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE orders(id INTEGER); INSERT INTO orders VALUES(1);";
            command.ExecuteNonQuery();
            Assert.True(File.Exists(path + "-wal"));
            Assert.True(File.Exists(path + "-shm"));
            task.Filters.Exclude = ["*.db", "*-shm"];
            Invalid("invalid_database", task);
            task.Filters.Exclude = ["*.db", "*-wal"];
            Invalid("invalid_database", task);
            task.Filters.Exclude = ["*.db", "*-wal", "*-shm"];
            TemplatePaths.ValidateLocal(task, Token);
        }
        string journal = NewFile("docs", "orders.db-journal");
        Invalid("invalid_database", task);
        task.Filters.Exclude.Add("*-journal");
        TemplatePaths.ValidateLocal(task, Token);
        task.Sources.Add(new TaskSource { Kind = SourceKinds.File, Path = journal });
        Invalid("invalid_database", task);
    }

    [Theory]
    [InlineData(DbEngines.SqlServer)]
    [InlineData(DbEngines.Oracle)]
    public void A_native_export_folder_must_be_outside_the_actual_source_selection(string engine)
    {
        string file = NewFile(Path.Combine("docs", "scratch", "staging"), "previous.bin");
        string staging = Path.GetDirectoryName(file)!;
        var source = new TaskSource { Path = Path.Combine(_root, "docs") };
        var task = new TaskDefinition
        {
            Sources = [source], DbServers = [new() { Engine = engine, BinDir = _root, BackupDirectory = staging }],
        };
        Invalid("invalid_database", task);
        source.Recursive = false;
        TemplatePaths.ValidateLocal(task, Token);
        source.Recursive = true;
        task.Filters.ExcludeDirs = ["scratch"];
        TemplatePaths.ValidateLocal(task, Token);
        task.Filters.ExcludeDirs = ["scratch/staging"];
        TemplatePaths.ValidateLocal(task, Token);
        source.Path = staging;
        Invalid("invalid_database", task);
        source.Kind = SourceKinds.File;
        source.Path = file;
        Invalid("invalid_database", task);
        source.Path = NewFile("docs", "readme.txt");
        TemplatePaths.ValidateLocal(task, Token);
    }

    [Fact]
    public void Database_programs_and_staging_use_existing_local_folders()
    {
        string file = NewFile("client", "tool");
        string staging = Directory.CreateDirectory(Path.Combine(_root, "staging")).FullName;
        var server = new TaskDatabaseServer { Engine = DbEngines.SqlServer, BinDir = file, BackupDirectory = staging };
        var task = new TaskDefinition { DbServers = [server] };
        Invalid("invalid_database", task);
        server.BinDir = Path.GetDirectoryName(file)!;
        TemplatePaths.ValidateLocal(task, Token);
        server.BackupDirectory = Path.Combine(staging, "missing");
        Invalid("invalid_database", task);
        server.BackupDirectory = staging;
        task.Destinations = [new() { Path = staging }];
        Invalid("invalid_destination", task);
    }

    [Fact]
    public void Cancellation_is_not_a_path_error()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => TemplatePaths.ValidateLocal(new TaskDefinition(), cancelled.Token));
    }

    private string NewFile(string folder, string name)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, folder)).FullName, name);
        File.WriteAllText(path, "unchanged");
        return path;
    }

    private static TaskDatabaseServer Sqlite(string path) => new() { Engine = DbEngines.Sqlite, DatabasePath = path };

    private static void Invalid(string code, TaskDefinition task)
    {
        var error = Assert.Throws<TemplateException>(() => TemplatePaths.ValidateLocal(task, Token));
        Assert.Equal(code, error.Code);
        Assert.Equal(code, error.Message);
        Assert.Null(error.InnerException);
    }
}
