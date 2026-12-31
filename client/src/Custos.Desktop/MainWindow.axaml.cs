using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Custos.Core;
using Custos.Gui;

namespace Custos.Desktop;

/// <summary>The main window: toolbar, task list, card, the tabs under them and the status bar (docs/client-ui.md).</summary>
internal sealed partial class MainWindow : Window
{
    private const double MinimumWindowWidth = 360;
    private const double MinimumWindowHeight = 320;
    private const double MinCardWidth = 160;
    private const double MinTabsHeight = 104;

    private readonly MainViewModel _vm;
    private readonly MainActions _actions;
    private readonly List<Icon> _sortArrows = [];
    private GridLength _cardWidth = new(350);
    private bool _selecting;
    private bool _replacingForLanguage;
    private bool _fitting;
    private (PixelRect WorkArea, double Scale)? _screenGeometry;

    /// <summary>Only for the XAML previewer of an IDE; the program uses <see cref="MainWindow(MainViewModel)"/>.</summary>
    public MainWindow()
        : this(new MainViewModel(new ServiceMonitor(), demo: true))
    {
    }

    public MainWindow(MainViewModel vm)
    {
        _vm = vm;
        _actions = new MainActions(this, vm);
        DataContext = vm;
        InitializeComponent();
        LogClipboard.Attach(Journal, ShowProblem);
        MinWidth = MinimumWindowWidth;
        MinHeight = MinimumWindowHeight;
        Top.ColumnDefinitions[0].MinWidth = 160;
        Body.RowDefinitions[0].MinHeight = 114;
        Body.RowDefinitions[2].MinHeight = MinTabsHeight;

        Toolbar.SizeChanged += (_, _) => FitToolbar();
        ToolbarEnd.SizeChanged += (_, _) => FitToolbar();
        PositionChanged += (_, _) => FitScreen(bringIntoView: false);
        ScalingChanged += OnScreenChanged;
        Screens.Changed += OnScreenChanged;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Normal)
            {
                Dispatcher.UIThread.Post(() => FitScreen(refit: true), DispatcherPriority.Background);
            }
        };
        Body.SizeChanged += (_, _) => FitContent();

        RestoreLayout();
        BuildHeader();
        ShowCardColumn();
        vm.PropertyChanged += OnViewModelChanged;
        vm.SelectionRestored += OnSelectionRestored;
        ActualThemeVariantChanged += (_, _) =>
        {
            TitleBar.Paint(this);
            BuildSettingsMenu();
        };
        BuildSettingsMenu();
    }

    public MainViewModel ViewModel => _vm;

    /// <summary>What the buttons do; the tests press them through here as well.</summary>
    public MainActions Actions => _actions;

    /// <summary>Set when the program quits: then the window really closes.</summary>
    public bool Quitting { get; set; }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        TitleBar.Paint(this);
        FitScreen();
        FitContent();

        FitToolbar();
    }

    /// <summary>Move actions into the overflow menu as the available window width decreases.</summary>
    private void FitToolbar()
    {
        if ((!_vm.ShowsTaskManagement && !_vm.ShowsRestore) || _fitting || !IsVisible)
        {
            return;
        }

        _fitting = true;
        try
        {
            ArrangeToolbar();
        }
        finally
        {
            _fitting = false;
        }
    }

    private void ArrangeToolbar()
    {
        const double separatorWidth = 13;
        double action = SettingsButton.Width;
        double available = ClientSize.Width - Toolbar.Margin.Left - Toolbar.Margin.Right;
        double create = _vm.ShowsTaskManagement ? FabPanel.DesiredSize.Width : 0;
        double full = create + 5 * action;
        full += _vm.ShowsTaskManagement ? 4 * action + separatorWidth : 0;
        full += _vm.ShowsTaskTest ? action : 0;
        full += _vm.ShowsRestore ? action + separatorWidth : 0;
        bool hasSpace = available >= full;
        bool showPrimaryActions = hasSpace || available >= create + 6 * action;
        bool showRun = showPrimaryActions || available >= create + 3 * action;
        bool showTaskChanges = hasSpace && _vm.ShowsTaskManagement;
        bool showRestore = hasSpace && _vm.ShowsRestore;

        EditButton.IsVisible = CloneButton.IsVisible = DeleteButton.IsVisible = ToggleButton.IsVisible = showTaskChanges;
        TaskChangesSeparator.IsVisible = showTaskChanges;
        RestoreButton.IsVisible = RestoreSeparator.IsVisible = showRestore;
        TestButton.IsVisible = _vm.ShowsTaskTest && hasSpace;
        CompactTestItem.IsVisible = _vm.ShowsTaskTest && !hasSpace;
        RunButton.IsVisible = showRun;
        StopButton.IsVisible = PauseButton.IsVisible = CardButton.IsVisible = showPrimaryActions;
        AdminBadge.IsVisible = _vm.ShowAdminsOnly && available >= full + 300;
        MoreButton.IsVisible = !hasSpace;
        CompactTaskItems.IsVisible = !hasSpace && _vm.ShowsTaskManagement;
        CompactRunItem.IsVisible = !showRun;
        CompactRunItems.IsVisible = !showPrimaryActions;
    }

    private void OnScreenChanged(object? sender, EventArgs e) => FitScreen();

    private void FitScreen(bool bringIntoView = true, bool refit = false)
    {
        if (!IsVisible || (Screens.ScreenFromWindow(this) ?? Screens.Primary) is not { } screen)
        {
            return;
        }

        var geometry = (screen.WorkingArea, screen.Scaling);
        if (geometry != _screenGeometry || refit)
        {
            _screenGeometry = geometry;
            ScreenFit.FitMain(this, screen, MinimumWindowWidth, MinimumWindowHeight);
            double menuHeight = Math.Max(100, Math.Floor(screen.WorkingArea.Height / screen.Scaling) - 80);
            MoreMenuScroll.MaxHeight = SettingsMenuScroll.MaxHeight = menuHeight;
        }

        if (bringIntoView)
        {
            Dispatcher.UIThread.Post(() => ScreenFit.MoveOnto(this), DispatcherPriority.Background);
        }
    }

    private void FitContent()
    {
        var rows = Body.RowDefinitions;
        rows[2].MaxHeight = Math.Max(MinTabsHeight, Body.Bounds.Height - rows[0].MinHeight - rows[1].ActualHeight);
        var columns = Top.ColumnDefinitions;
        columns[2].MaxWidth = Math.Max(MinCardWidth, Body.Bounds.Width * 0.46);

        double width = ClientSize.Width;
        bool compact = width < 780;
        StatusBar.ColumnDefinitions[1].Width = compact ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        StatusBar.ColumnDefinitions[3].Width = compact ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        StatusUser.MaxWidth = compact ? Math.Max(75, width * 0.24) : double.PositiveInfinity;
        SupportLinkText.IsVisible = !compact;
        LogCountText.IsVisible = width >= 480;
        foreach (var controls in new Control[] { LogFilters, HistoryNoteText })
        {
            Grid.SetRow(controls, compact ? 1 : 0);
            Grid.SetColumn(controls, compact ? 0 : 2);
            Grid.SetColumnSpan(controls, compact ? 3 : 1);
        }
    }

    /// <summary>Closing the window leaves CUSTOS in the tray, as Custos.exe does. The program password typed for this
    /// window is forgotten (section 4), and the size and the panes are kept for the next time.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_replacingForLanguage)
        {
            SaveLayout();
        }
        if (!_replacingForLanguage && !Quitting && DesktopPlatform.Current.KeepsWindowInTray)
        {
            e.Cancel = true;
            Hide();
            _vm.Monitor.Lock();
        }

        base.OnClosing(e);
    }

    internal void CloseForLanguageChange()
    {
        _replacingForLanguage = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        Screens.Changed -= OnScreenChanged;

        _vm.PropertyChanged -= OnViewModelChanged;
        _vm.SelectionRestored -= OnSelectionRestored;
        base.OnClosed(e);
    }

    /// <summary>The size and place of the window and of its panes, as this user left them (ui.json, at 100 % scale).</summary>
    private void RestoreLayout()
    {
        var ui = _vm.Ui;
        RestoreBounds(ui);

        if (ui.Maximized)
        {
            WindowState = WindowState.Maximized;
        }

        _vm.ShowCard = ui.CardVisible;
        if (ui.CardWidth is { } cardWidth && cardWidth >= MinCardWidth && cardWidth <= 2000)
        {
            _cardWidth = new GridLength(ui.CardWidth.Value);
        }

        if (ui.TabsHeight is { } tabsHeight && tabsHeight >= MinTabsHeight && tabsHeight <= 2000)
        {
            Body.RowDefinitions[2].Height = new GridLength(ui.TabsHeight.Value);
        }

        _vm.LogLevel = Core.Agent.LogFilterLevels.IsKnown(ui.JournalLevel) ? ui.JournalLevel : Core.Agent.LogFilterLevels.All;
        _vm.LogSelectedOnly = ui.JournalSelectedOnly;
        _vm.IsHistoryTab = ui.BottomTab == 1;
        _vm.IsProgressTab = ui.BottomTab == 2;
        _vm.IsLogTab = ui.BottomTab is not (1 or 2);
    }

    private void RestoreBounds(UiState ui)
    {
        bool savedWidth = ui.Width is > 0 and <= 10000;
        bool savedHeight = ui.Height is > 0 and <= 10000;
        if (savedWidth)
        {
            Width = Math.Max(MinimumWindowWidth, ui.Width.GetValueOrDefault());
        }

        if (savedHeight)
        {
            Height = Math.Max(MinimumWindowHeight, ui.Height.GetValueOrDefault());
        }

        Screen? screen = null;
        PixelPoint? saved = null;
        if (ui.Left is { } left && ui.Top is { } top)
        {
            var title = new PixelPoint(left + 40, top + 20);
            screen = Screens.All.FirstOrDefault(candidate => candidate.WorkingArea.Contains(title));
            if (screen is not null)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                saved = new PixelPoint(left, top);
            }
        }

        if ((screen ?? Screens.ScreenFromWindow(this) ?? Screens.Primary) is { } startScreen)
        {
            bool fits = ScreenFit.FitMain(this, startScreen, MinimumWindowWidth, MinimumWindowHeight);
            if (saved is { } position)
            {
                Position = ScreenFit.ClampMainPosition(this, position, startScreen);
            }

            if (!fits && !savedWidth && !savedHeight)
            {
                WindowState = WindowState.Maximized;
            }
        }
    }

    internal void SaveLayout()
    {
        var ui = _vm.Ui;
        ui.Maximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            ui.Left = Position.X;
            ui.Top = Position.Y;
            ui.Width = (int)Math.Round(ClientSize.Width);
            ui.Height = (int)Math.Round(ClientSize.Height);
        }

        ui.CardVisible = _vm.ShowCard;
        if (CardPane.Bounds.Width > 0)
        {
            ui.CardWidth = (int)Math.Round(CardPane.Bounds.Width);
        }

        ui.TabsHeight = (int)Math.Round(Body.RowDefinitions[2].ActualHeight);
        ui.BottomTab = _vm.IsHistoryTab ? 1 : _vm.IsProgressTab ? 2 : 0;
        ui.JournalLevel = _vm.LogLevel;
        ui.JournalSelectedOnly = _vm.LogSelectedOnly;
        ui.Save();
    }

    /// <summary>The column headers of the task list: a click sorts, a second click turns the order round.</summary>
    private void BuildHeader()
    {
        string[] titles = [Strings.ColumnTask, Strings.ColumnType, Strings.ColumnSchedule, Strings.ColumnLastRun, Strings.ColumnResult,
            Strings.ColumnNextRun, DesktopStrings.ColumnSourceVolume];
        var theme = this.FindResource("HeaderButton") as ControlTheme;
        for (int i = 0; i < titles.Length; i++)
        {
            int column = i;
            bool volume = column == titles.Length - 1;
            if (volume && !TaskRow.ShowsSourceVolume)
            {
                break;
            }

            var arrow = new Icon { Size = 18, Kind = "arrow_upward", IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
            var text = new TextBlock { Text = titles[i], VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var button = new Button
            {
                Theme = theme,
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { text, arrow } },
            };
            button.Click += (_, _) =>
            {
                _vm.SortBy(column);
                ShowSort();
            };
            Grid.SetColumn(button, volume ? 1 : i == 0 ? 0 : i + 1);
            Header.Children.Add(button);
            _sortArrows.Add(arrow);
        }

        ShowSort();
    }

    private void ShowSort()
    {
        for (int i = 0; i < _sortArrows.Count; i++)
        {
            _sortArrows[i].IsVisible = i == _vm.SortColumn;
            _sortArrows[i].Kind = _vm.SortAscending ? "arrow_upward" : "arrow_downward";
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ShowAdminsOnly))
        {
            FitToolbar();
        }

        if (e.PropertyName == nameof(MainViewModel.ShowCard))
        {
            ShowCardColumn();
        }
        else if (e.PropertyName == nameof(MainViewModel.ColorChoice))
        {
            // Every open window: the window of the status-only mode, the editor, a dialog.
            if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var window in desktop.Windows)
                {
                    TitleBar.Paint(window);
                }
            }

            TitleBar.Paint(this);
            BuildSettingsMenu();
        }
        else if (e.PropertyName == nameof(MainViewModel.ThemeNow))
        {
            BuildSettingsMenu();
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedTask) && !_selecting)
        {
            ShowSelection();
        }
    }

    /// <summary>Puts the selection of the model into the list (after it was made anew, or a new task was selected).</summary>
    internal void ShowSelection()
    {
        _selecting = true;
        try
        {
            var selection = TaskList.Selection;
            selection.BeginBatchUpdate();
            selection.Clear();
            foreach (var row in _vm.Selection)
            {
                int index = _vm.Tasks.IndexOf(row);
                if (index >= 0)
                {
                    selection.Select(index);
                }
            }

            selection.EndBatchUpdate();
            if (_vm.SelectedTask is { } current)
            {
                TaskList.ScrollIntoView(current);
            }
        }
        finally
        {
            _selecting = false;
        }
    }

    private void OnSelectionRestored(object? sender, EventArgs e) => ShowSelection();

    private void OnTaskSelection(object? sender, SelectionChangedEventArgs e)
    {
        if (_selecting)
        {
            return;
        }

        _selecting = true;
        try
        {
            _vm.Select([.. _vm.Tasks.Where(r => TaskList.SelectedItems?.Contains(r) == true)]);
        }
        finally
        {
            _selecting = false;
        }
    }

    /// <summary>«Карточка» off gives the list the whole width; on brings the card back at the width it had.</summary>
    private void ShowCardColumn()
    {
        var columns = Top.ColumnDefinitions;
        if (_vm.ShowCard)
        {
            columns[1].Width = new GridLength(14);
            columns[2].MinWidth = MinCardWidth;
            columns[2].Width = _cardWidth;
        }
        else
        {
            if (CardPane.Bounds.Width > 0)
            {
                _cardWidth = new GridLength(CardPane.Bounds.Width);
            }

            columns[1].Width = new GridLength(0);
            columns[2].MinWidth = 0;
            columns[2].Width = new GridLength(0);
        }

        CardSplitter.IsVisible = _vm.ShowCard;
        CardPane.IsVisible = _vm.ShowCard;
    }

    /// <summary>
    /// The «Настройки» menu: the theme of the CUSTOS settings (for all users) and the colour of this user, each with
    /// a check on the one in use; a colour shows a round sample (its main colour on its background, in the theme now
    /// shown).
    /// </summary>
    private void BuildSettingsMenu()
    {
        var theme = this.FindResource("Swatch") as ControlTheme;
        ThemeMenu.Children.Clear();
        if (_vm.ShowsSettings)
        {
            foreach (var (id, icon, text) in (ReadOnlySpan<(string, string, string)>)[
                (Core.Model.Themes.Auto, "brightness_auto", DesktopPlatform.Current.ThemeAuto),
                (Core.Model.Themes.Light, "light_mode", Strings.ThemeLight),
                (Core.Model.Themes.Dark, "dark_mode", Strings.ThemeDark)])
            {
                var item = MenuChoice(theme, "theme", id == _vm.ThemeNow, new Icon { Kind = icon }, text);
                string chosen = id;
                item.Click += (_, _) =>
                {
                    CloseMenu(item);
                    Safe.Run(() => _actions.SetThemeAsync(chosen), ShowProblem);
                    BuildSettingsMenu();
                };
                ThemeMenu.Children.Add(item);
            }
        }

        ColorMenu.Children.Clear();
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        foreach (string id in Palettes.Ids)
        {
            var (primary, surface) = Palettes.Sample(id, dark);
            var sample = new Panel
            {
                Width = 24,
                Height = 24,
                Children =
                {
                    new Ellipse { Fill = new SolidColorBrush(surface), Stroke = this.FindResource("OutlineVariant") as IBrush, StrokeThickness = 1 },
                    new Ellipse { Width = 14, Height = 14, Fill = new SolidColorBrush(primary) },
                },
            };
            var item = MenuChoice(theme, "color", id == _vm.ColorChoice, sample, Palettes.Title(id));
            string chosen = id;
            item.Click += (_, _) =>
            {
                CloseMenu(item);
                _vm.ColorChoice = chosen;
            };
            ColorMenu.Children.Add(item);
        }
    }

    private static RadioButton MenuChoice(ControlTheme? theme, string group, bool on, Control lead, string text) => new()
    {
        Theme = theme,
        GroupName = group,
        IsChecked = on,
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Children = { lead, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } },
        },
    };

    private void OnCreate(object? sender, RoutedEventArgs e) => Safe.Run(_actions.CreateAsync, ShowProblem);

    private void OnApplication(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.CreateApplicationAsync);

    private void OnStorage(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.AnalyzeStorageAsync);

    private void OnEdit(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.EditAsync);

    private void OnClone(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.CloneAsync);

    private void OnDelete(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.DeleteAsync);

    private void OnToggle(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.ToggleAsync);

    private void OnTest(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.TestAsync);

    private void OnMigrateSnapshot(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.MigrateSnapshotAsync);

    private void OnReviewSnapshot(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.ReviewSnapshotAsync);

    private void OnManageSnapshotCopies(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.ManageSnapshotCopiesAsync);

    private void OnPathArchive(object? sender, RoutedEventArgs e) => Safe.Run(_actions.ConfigureArchiveAsync, ShowProblem);

    private void OnPathSettings(object? sender, RoutedEventArgs e) => Safe.Run(_actions.ConfigurePathsAsync, ShowProblem);

    private void OnTaskPreview(object? sender, RoutedEventArgs e) => Safe.Run(() => TaskPreviewDialog.ShowAsync(this, _vm), ShowProblem);

    private void OnPathJournal(object? sender, RoutedEventArgs e) => _vm.ShowSelectedJournal();

    private void OnPathReport(object? sender, RoutedEventArgs e) => Safe.Run(async () =>
    {
        if (_vm.Card?.PathCheck?.ReportPath is { } path && Path.IsPathFullyQualified(path)
            && string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase)
            && await StorageProvider.TryGetFileFromPathAsync(path) is { } report
            && await Launcher.LaunchFileAsync(report))
        {
            return;
        }

        await Dialogs.Show(this, DesktopStrings.PathCheckReportUnavailable);
    }, ShowProblem);

    private void OnRun(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.RunAsync);

    private void OnStop(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.StopAsync);

    private void OnPause(object? sender, RoutedEventArgs e) => ToolbarAction(sender, _actions.PauseAsync);

    private void ToolbarAction(object? sender, Func<Task> action)
    {
        CloseMenu(sender);
        Safe.Run(action, ShowProblem);
    }

    private void OnCompactCard(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        _vm.ShowCard = !_vm.ShowCard;
    }

    /// <summary>An item of the menu of the task list (a right click); its Tag says which.</summary>
    private void OnTaskMenu(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        Func<Task>? work = (sender as Control)?.Tag switch
        {
            "test" => _actions.TestAsync,
            "run" => _actions.RunAsync,
            "stop" => _actions.StopAsync,
            "edit" => _actions.EditAsync,
            "clone" => _actions.CloneAsync,
            "delete" => _actions.DeleteAsync,
            "toggle" => _actions.ToggleAsync,
            _ => null,
        };
        if (work is not null)
        {
            Safe.Run(work, ShowProblem);
        }
        else
        {
            TaskList.SelectAll();
        }
    }

    private void OnAuthorTemplate(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        Safe.Run(_actions.AuthorTemplateAsync, ShowProblem);
    }

    private void OnOpenTemplate(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        Safe.Run(_actions.OpenTemplateAsync, ShowProblem);
    }

    private void OnImport(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        Safe.Run(_actions.ImportAsync, ShowProblem);
    }

    private void OnExport(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        Safe.Run(_actions.ExportAsync, ShowProblem);
    }

    private void OnCobianImport(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        Safe.Run(_actions.CobianImportAsync, ShowProblem);
    }

    private void OnRestore(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        Safe.Run(_actions.RestoreAsync, ShowProblem);
    }

    /// <summary>A double click on a run of the history: its log (section 6.10).</summary>
    private void OnHistoryDoubleTapped(object? sender, TappedEventArgs e) => OpenRunLog(sender);

    private void OnHistoryKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OpenRunLog(sender);
        }
    }

    private void OpenRunLog(object? sender)
    {
        if (sender is ListBox { SelectedItem: HistoryRow row })
        {
            var log = new RunLogWindow(_vm.IsDemo ? null : _vm.Monitor, row.Run);
            Safe.Run(() => log.ShowDialog(this), ShowProblem);
        }
    }

    private void OnInstallUpdate(object? sender, RoutedEventArgs e) => Safe.Run(_actions.InstallUpdateAsync, ShowProblem);

    /// <summary>«Что нового»: the page of the release on GitHub.</summary>
    private void OnReleasePage(object? sender, RoutedEventArgs e)
    {
        if (_vm.Monitor.Snapshot?.ProgramUpdate.PageUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            Safe.Run(async () => await Launcher.LaunchUriAsync(uri), ShowProblem);
        }
    }

    private void OnProfiles(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        Safe.Run(_actions.ProfilesAsync, ShowProblem);
    }

    private void OnSettings(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        Safe.Run(_actions.SettingsAsync, ShowProblem);
    }

    /// <summary>A double click: the task editor for those who may change tasks, else the card.</summary>
    private void OnTaskDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm.CanEditOne)
        {
            Safe.Run(_actions.EditAsync, ShowProblem);
        }
        else if (!_vm.ShowCard)
        {
            _vm.ShowCard = true;
        }
    }

    private void OnTaskKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None && _vm.CanDelete)
        {
            e.Handled = true;
            Safe.Run(_actions.DeleteAsync, ShowProblem);
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None && _vm.CanEditOne)
        {
            e.Handled = true;
            Safe.Run(_actions.EditAsync, ShowProblem);
        }
    }

    private void OnLogLevel(object? sender, RoutedEventArgs e)
    {
        CloseMenu(sender);
        if ((sender as Control)?.Tag is string level)
        {
            _vm.LogLevel = level;
        }
    }

    private async void OnDonate(object? sender, RoutedEventArgs e)
    {
        try
        {
            await Launcher.LaunchUriAsync(new Uri(CustosInfo.DonatePage));
        }
        catch (InvalidOperationException)
        {
            // No browser to open the page with.
        }
    }

    private void OnSnackClose(object? sender, RoutedEventArgs e) => _vm.DismissSnack();

    /// <summary>A request the service refused or could not answer: its words in the snackbar.</summary>
    private void ShowProblem(Exception ex) => _vm.Snack(ex.Message);

    /// <summary>A menu item was clicked: the menu goes away, as menus do.</summary>
    private static void CloseMenu(object? sender)
    {
        if (sender is ILogical item && item.FindLogicalAncestorOfType<Popup>() is { } popup)
        {
            popup.Close();
        }
    }
}
