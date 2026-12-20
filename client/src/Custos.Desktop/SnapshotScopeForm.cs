using Custos.Core.Model;
using Custos.Core.Remote;
using Custos.Gui;

#if CUSTOS_MAC
using Custos.Desktop;
namespace Custos.Mac.Gui;
#else
namespace Custos.Desktop;
#endif

/// <summary>Source selection only. An existing grant is read-only. Editing this form always requests a new one.</summary>
internal sealed class SnapshotScopeForm
{
    private static readonly string[] Engines = ["", DbEngines.MariaDb, DbEngines.MySql, DbEngines.PostgreSql, DbEngines.Sqlite];
    private readonly TextItem _roots = new(DesktopStrings.SnapshotRoot) { Multiline = true, Lines = 3, Placeholder = "/srv/data" };
    private readonly TextItem _excludes = new(DesktopStrings.SnapshotExcludes)
    {
        Multiline = true, Lines = 3, Placeholder = "/srv/data/*/cache", Help = DesktopStrings.SnapshotExcludesHint,
    };
    private readonly ChoiceItem _engine = new(DesktopStrings.SnapshotEngine,
        [DesktopStrings.SnapshotNoEngine, .. Engines.Skip(1).Select(DbEngines.Title)], width: 240);
    private readonly NumberItem _port = new(Strings.DbPort.TrimEnd(':', ' '), 3306, 1, 65535, 90);
    private readonly NoteItem _sqlitePaths = new(DesktopStrings.SnapshotSqlitePaths);
    private readonly TextItem _names = new(null) { Multiline = true, Lines = 3 };
    private readonly NoteItem _timing = new(DesktopStrings.SnapshotTiming);
    private readonly CheckItem _filesOnly = new(DesktopStrings.SnapshotMigrationFiles);
    private bool _hadDatabases;

    internal SnapshotScopeForm()
    {
        _engine.OnChange = EngineChanged;
        EngineChanged();
    }

    internal void AddTo(ICollection<FormItem> items)
    {
        items.Add(new NoteItem(DesktopStrings.SnapshotIntro));
        items.Add(_roots);
        items.Add(_excludes);
        items.Add(new RowItem(_engine, _port));
        items.Add(_sqlitePaths);
        items.Add(_names);
        items.Add(_timing);
        items.Add(_filesOnly);
    }

    private void EngineChanged()
    {
        string engine = Engines[_engine.Selected];
        bool enabled = engine.Length > 0;
        bool sqlite = engine == DbEngines.Sqlite;
        _port.IsVisible = DbEngines.IsSqlDump(engine);
        _port.IsEnabled = engine == DbEngines.PostgreSql;
        _port.Value = _port.IsEnabled ? 5432 : 3306;
        _names.IsVisible = _timing.IsVisible = enabled;
        _sqlitePaths.IsVisible = sqlite;
        _names.Label = sqlite ? DesktopStrings.SnapshotSqliteFiles : DesktopStrings.SnapshotNames;
        _names.Help = sqlite ? DesktopStrings.SnapshotSqliteHint : DesktopStrings.SnapshotNamesHint;
        _names.Placeholder = sqlite ? "/srv/data/site.sqlite" : null;
        _timing.Text = sqlite ? DesktopStrings.SnapshotSqliteTiming : DesktopStrings.SnapshotTiming;
        _names.Text = "";
        _names.Error = null;
        _filesOnly.IsVisible = !enabled && _hadDatabases;
        _filesOnly.Load(false);
    }

    /// <summary>Only copy the server-side lists and exact, single-engine database selections.
    /// No implicit "all", shared credentials, remote shell options or destination fields.</summary>
    internal string Prefill(TaskSource source)
    {
        _engine.Load(0);
        if (source.Helper is not { } settings)
        {
            _hadDatabases = true;
            EngineChanged();
            return DesktopStrings.SnapshotMigrationUnknown;
        }

        // Match helper.conf normalization. Never interpret a newline in a stored value as a second entry.
        static string Paths(List<string> paths) => string.Join(Environment.NewLine,
            paths.Select(path => SnapshotWorkspace.Literal(path.Trim().TrimEnd('/') is { Length: > 0 } value ? value : "/")));
        _roots.Load(Paths(settings.Roots));
        _excludes.Load(Paths(settings.Excludes));
        _hadDatabases = settings.DbEngines.Count > 0 || source.Databases is not null;
        EngineChanged();
        bool exact = false;
        if (string.IsNullOrWhiteSpace(settings.DbDefaultsFile)
            && source.Databases is { AllDatabases: false, Include.Count: > 0 } choice
            && RemoteDatabaseChoice.TrySplit(choice.Include[0], out string engine, out _)
            && DbEngines.IsSqlDump(engine) && settings.DbEngines.Contains(engine))
        {
            var names = RemoteDatabaseChoice.Names(choice.Include, engine);
            if (names.Count == choice.Include.Count && names.All(name => !settings.DbExclude.Any(item => item.Trim() == name)
                && SnapshotScope.ValidDatabase(engine, name)))
            {
                _engine.Selected = Array.IndexOf(Engines, engine);
                _names.Load(string.Join(Environment.NewLine, names));
                exact = true;
            }
        }

        string databases = source.Databases switch
        {
            { AllDatabases: false } selected => Strings.Format(DesktopStrings.SnapshotMigrationSelected, selected.Include.Count),
            _ when !_hadDatabases => "0",
            { Exclude.Count: > 0 } all => Strings.Format(DesktopStrings.SnapshotMigrationExcept, all.Exclude.Count),
            _ => DesktopStrings.SnapshotMigrationAll,
        };
        var summary = new List<string>
        {
            Strings.Format(DesktopStrings.SnapshotMigrationScope, settings.Roots.Count, settings.Excludes.Count, databases),
        };
        if (settings.Excludes.Any(mask => mask.IndexOfAny(['*', '?']) >= 0))
        {
            summary.Add(DesktopStrings.SnapshotMigrationMasks);
        }
        if (_hadDatabases && !exact)
        {
            summary.Add(DesktopStrings.SnapshotMigrationManual);
        }
        return string.Join(Environment.NewLine, summary);
    }

    internal string? Read(out string root, out SnapshotScope? scope)
    {
        // Preserve spaces and duplicates verbatim for the shared validator. Only empty lines are skipped.
        static string[] Lines(TextItem item) => item.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        _roots.Error = _excludes.Error = _names.Error = null;
        scope = null;
        string[] roots = Lines(_roots);
        string[] excludes = Lines(_excludes);
        root = roots.FirstOrDefault() ?? "";
        if (!root.StartsWith('/') || root == "/")
        {
            return DesktopStrings.SnapshotEnterRoot;
        }
        if (_filesOnly.IsVisible && !_filesOnly.On)
        {
            return DesktopStrings.SnapshotConsent;
        }
        if (_engine.Selected == 0 && roots.Length == 1 && excludes.Length == 0)
        {
            // The original, literal single-folder protocol also accepts longer paths.
            return null;
        }

        if (roots.Length == 1 && !SnapshotScope.ValidPath(root, false))
        {
            _roots.Error = DesktopStrings.SnapshotBadRoots;
            return DesktopStrings.SnapshotInvalidScope;
        }
        string engine = Engines[_engine.Selected];
        bool hasPort = DbEngines.IsSqlDump(engine);
        if (hasPort && !_port.IsValid)
        {
            return _port.Range();
        }

        var selection = new SnapshotScope(roots, excludes, engine,
            hasPort ? _port.Value : 0, engine.Length > 0 ? Lines(_names) : []);
        TextItem field = _roots;
        string message = DesktopStrings.SnapshotBadRoots;
        try
        {
            // Locate the field by validating prefixes with the same rules as the service.
            if (roots.Length > 1)
            {
                new SnapshotScope(roots, [], "", 0, []).Validate(root);
            }
            if (excludes.Length > 0)
            {
                field = _excludes;
                message = DesktopStrings.SnapshotBadExcludes;
                new SnapshotScope(roots, excludes, "", 0, []).Validate(root);
            }
            field = _names;
            message = engine == DbEngines.Sqlite ? DesktopStrings.SnapshotBadSqlite : DesktopStrings.SnapshotBadNames;
            selection.Validate(root);
            scope = selection;
            return null;
        }
        catch (InvalidDataException)
        {
            field.Error = message;
            return DesktopStrings.SnapshotInvalidScope;
        }
    }

    internal static string Summary(SnapshotScope scope) =>
        Strings.Format(DesktopStrings.SnapshotScopeSummary, scope.Roots.Length, scope.Excludes.Length, scope.Databases.Length);

    internal static void Show(ICollection<FormItem> items, SnapshotScope? scope)
    {
        if (scope is null)
        {
            return;
        }

        static string List(string[] values) => string.Join(Environment.NewLine, values.Select(SnapshotWorkspace.Literal));
        items.Add(new InfoItem("folder", DesktopStrings.SnapshotRoot, List(scope.Roots)));
        if (scope.Excludes.Length > 0)
        {
            items.Add(new InfoItem("filter_list", DesktopStrings.SnapshotExcludes, List(scope.Excludes)));
        }
        if (scope.Engine.Length > 0)
        {
            bool sqlite = scope.Engine == DbEngines.Sqlite;
            string title = sqlite ? Strings.Format(DesktopStrings.SnapshotSqliteDetails, scope.Databases.Length)
                : Strings.Format(DesktopStrings.SnapshotDatabaseDetails, DbEngines.Title(scope.Engine), scope.Port, scope.Databases.Length);
            items.Add(new InfoItem("database", title, List(scope.Databases)));
            items.Add(new NoteItem(sqlite ? DesktopStrings.SnapshotSqliteTiming : DesktopStrings.SnapshotTiming));
        }
    }
}
