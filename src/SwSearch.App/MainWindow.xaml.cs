using System.ComponentModel;
using System.Collections.Specialized;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using SwSearch.WebUi;
using SwSearch.WebUi.Native;
using SwSearch.WebUi.Security;
using Forms = System.Windows.Forms;

namespace SwSearch.App;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _nativeColumnApplyTimer;
    private readonly DispatcherTimer _nativeColumnPersistenceTimer;
    private readonly SettingsPersistenceCoordinator _settingsSaver;
    private CompositionWebViewHost? _webView;
    private readonly DispatcherTimer _webViewIdleTeardownTimer;
    private readonly DesktopWebBridge _bridge;
    private readonly NativeResultsListView _nativeResultsList;
    private readonly Forms.Panel _nativeResultsPanel;
    private readonly Forms.Panel _nativeResultsViewport;
    private readonly NativeStatusPanel _nativeStatusPanel;
    private readonly Forms.Label _nativeStatusText;
    private readonly Forms.Label _nativeProgressText;
    private readonly Forms.Label _nativeResultCountText;
    private readonly Forms.Button _nativeShellStatusRetryButton;
    private readonly NativeShellResultsColumnHeader _nativeColumnHeader;
    private readonly Forms.Panel _nativeShellFailurePanel;
    private readonly Forms.Label _nativeShellFailureMessage;
    private readonly DispatcherTimer _nativeShellDebounceTimer;
    private CancellationTokenSource? _nativeShellPagingCancellation;
    private readonly CancellationTokenSource _nativeShellLifetime = new();
    private long _nativeShellGeneration;
    private int _nativeShellRefreshQueued;
    // The foreground view raises ordinary collection events for each item in
    // a ReplaceAll.  Explorer must never turn those individual UI changes into
    // a new all-pages Broker crawl: a snapshot is requested only after the
    // final Reset that marks one complete result page as committed.
    private string? _nativeShellRequestedSnapshotKey;
    private string? _nativeShellSeededSnapshotKey;
    private int _nativeShellSeededOffset;
    private long? _nativeShellSeededRevision;
    private string? _nativeShellSeededFingerprint;
    private string[]? _nativeShellSeededPaths;
    private int _nativeShellPageResetCount;
    private int _nativeShellPageResetRetryScheduled;
    private int _nativeShellUnavailableRetryScheduled;
    private string? _nativeShellAvailabilityNotice;
    private bool _nativeShellShutdownStarted;
    private Window? _preferencesWindow;
    private CompositionWebViewHost? _preferencesWebView;
    private bool _preferencesWindowClosing;
    private bool _statusRefreshRunning;
    private bool _nativeResultsHostAttached;
    private int _loadedInitializationStarted;
    private bool _closed;
    private bool _closeFlushStarted;
    private bool _closeFlushCompleted;
    private int[]? _lastAppliedNativeColumnWidths;
    private readonly TrayLifetimeState _trayLifetime = new();

    internal event Action? HiddenToTray;

    public MainWindow(MainViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
        _settingsSaver = viewModel.SettingsPersistence;
        _bridge = new DesktopWebBridge(viewModel, UserPreferencesRepository.CreateFailSoft(
            () => new UserPreferencesRepository(languageResolver: () => viewModel.UiLanguageEffective)));
        _webViewIdleTeardownTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMinutes(5),
        };
        _webViewIdleTeardownTimer.Tick += (_, _) =>
        {
            _webViewIdleTeardownTimer.Stop();
            TearDownToolbarWebViewForLongHide();
        };
        EnsureToolbarWebView(initialize: false);
        _nativeResultsList = CreateNativeResultsList();
        _nativeResultsPanel = CreateNativeResultsPanel(
            out _nativeColumnHeader,
            out _nativeResultsViewport,
            out _nativeShellFailurePanel,
            out _nativeShellFailureMessage);
        ViewModel.UiLanguageChanged += ViewModelOnUiLanguageChanged;
        _nativeColumnApplyTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _nativeColumnApplyTimer.Tick += (_, _) =>
        {
            _nativeColumnApplyTimer.Stop();
            ConfigureNativeShellColumns();
        };
        _nativeColumnPersistenceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _nativeColumnPersistenceTimer.Tick += (_, _) =>
        {
            _nativeColumnPersistenceTimer.Stop();
            ViewModel.SaveNativeShellColumnRatios(_nativeColumnHeader.SnapshotRatios());
        };
        _nativeColumnHeader.ColumnWidthsChanged += (_, _) => ScheduleNativeShellColumnConfiguration();
        _nativeColumnHeader.ColumnResizeCompleted += (_, _) =>
        {
            ScheduleNativeShellColumnConfiguration();
            _nativeColumnPersistenceTimer.Stop();
            _nativeColumnPersistenceTimer.Start();
        };
        ConfigureNativeShellColumns();
        _nativeStatusPanel = new NativeStatusPanel();
        _nativeStatusText = _nativeStatusPanel.StatusLabel;
        // Trailing debounce for native Shell repopulation. Continuous typing
        // commits a new result page every few keystrokes; restarting this quiet
        // window keeps the Explorer view from being cleared and refilled once
        // per intermediate query.
        _nativeShellDebounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _nativeShellDebounceTimer.Tick += NativeShellDebounceTimerOnTick;
        _nativeProgressText = _nativeStatusPanel.ProgressLabel;
        _nativeResultCountText = _nativeStatusPanel.ResultCountLabel;
        _nativeShellStatusRetryButton = _nativeStatusPanel.RetryButton;
        _nativeShellStatusRetryButton.Click += (_, _) => RetryNativeResultsHost();
        NativeStatusContainer.Child = _nativeStatusPanel;
        ApplyUiLanguage();
        _bridge.StateReady += BridgeOnStateReady;
        _bridge.PreferencesStateReady += BridgeOnPreferencesStateReady;
        _bridge.FileDragArmed += BridgeOnFileDragArmed;
        ViewModel.Results.CollectionChanged += ViewModelOnResultsCollectionChanged;
        ViewModel.PropertyChanged += ViewModelOnPropertyChanged;

        _statusTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _statusTimer.Tick += async (_, _) => await RefreshRuntimeStatusAsync();
        Closing += MainWindow_OnClosing;
        Closed += MainWindow_OnClosed;
        Loaded += MainWindow_OnLoaded;
        StateChanged += MainWindow_OnStateChanged;
    }

    private NativeResultsListView CreateNativeResultsList()
    {
        var list = new NativeResultsListView
        {
            Dock = Forms.DockStyle.Fill,
        };
        list.HandleCreated += NativeShellResultsOnReady;
        list.ActionRequested += NativeResultsListOnActionRequested;
        list.ActionFailed += (_, message) => ViewModel.ReportFileActionFailure(message);
        return list;
    }

    private void NativeResultsListOnActionRequested(object? sender, NativeResultActionEventArgs e)
    {
        if (_closed || e.Rows.Count == 0)
        {
            return;
        }

        var item = new SearchResultItem(e.Rows[0].ToSearchHit());
        switch (e.Action)
        {
            case NativeResultAction.Open:
                ViewModel.Open(item);
                break;
            case NativeResultAction.ViewProperties:
                ViewModel.ViewProperties(item);
                break;
            case NativeResultAction.Reveal:
                ViewModel.Reveal(item);
                break;
            case NativeResultAction.CopyPath when e.Rows.Count == 1:
                ViewModel.CopyPath(item);
                break;
            case NativeResultAction.CopyPath:
                try
                {
                    Clipboard.SetText(string.Join(Environment.NewLine, e.Rows.Select(static row => row.FullPath)));
                }
                catch (System.Runtime.InteropServices.ExternalException exception)
                {
                    ViewModel.ReportFileActionFailure(exception.Message);
                }
                break;
        }
    }

    internal MainViewModel ViewModel => (MainViewModel)DataContext;

    internal bool CanApplyBackgroundSettings => !_closed;

    /// <summary>
    /// Creates the desktop result area from native controls only.  The
    /// WebView above this panel is deliberately a small command toolbar; it
    /// never paints a duplicate HTML result table over the native list.
    /// </summary>
    private Forms.Panel CreateNativeResultsPanel(
        out NativeShellResultsColumnHeader columnHeader,
        out Forms.Panel resultsViewport,
        out Forms.Panel failurePanel,
        out Forms.Label failureMessage)
    {
        var panel = new Forms.Panel
        {
            Dock = Forms.DockStyle.Fill,
            BackColor = System.Drawing.SystemColors.Window,
            Margin = Forms.Padding.Empty,
            Padding = Forms.Padding.Empty,
        };

        // The virtual list keeps its own header hidden: this clickable header
        // owns Broker-side sorting (never a local sort of the loaded page),
        // proportional widths and localization for the same five columns,
        // including the per-row matched property name and value.
        columnHeader = new NativeShellResultsColumnHeader();
        columnHeader.ColumnInvoked += (_, eventArgs) => ApplyNativeSortCycle(eventArgs.ColumnId);

        resultsViewport = new Forms.Panel
        {
            Dock = Forms.DockStyle.Fill,
            BackColor = System.Drawing.SystemColors.Window,
        };
        resultsViewport.Controls.Add(_nativeResultsList);

        // A failed result session must not leave the main
        // window as a silent blank rectangle.  Keep the failure presentation
        // entirely native, above the result list, and let users retry the
        // connection without pretending an HTML result table still exists.
        failurePanel = new Forms.Panel
        {
            Dock = Forms.DockStyle.Fill,
            BackColor = System.Drawing.SystemColors.Window,
            Visible = true,
        };
        failureMessage = new Forms.Label
        {
            AutoSize = false,
            Dock = Forms.DockStyle.Top,
            Height = 56,
            Padding = new Forms.Padding(18, 14, 18, 4),
            TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
            ForeColor = System.Drawing.SystemColors.ControlText,
            Text = "正在初始化原生文件视图…",
        };
        var retry = new Forms.Button
        {
            AutoSize = true,
            Location = new System.Drawing.Point(18, 64),
            Text = "重试",
            AccessibleName = "重试原生文件视图",
        };
        retry.Click += (_, _) => RetryNativeResultsHost();
        failurePanel.Controls.Add(retry);
        failurePanel.Controls.Add(failureMessage);
        resultsViewport.Controls.Add(failurePanel);
        panel.Controls.Add(resultsViewport);
        panel.Controls.Add(columnHeader);
        return panel;
    }

    private void ApplyNativeSortCycle(string column)
    {
        var direction = NativeShellSortCycle.NextDirection(
            ViewModel.CurrentSortColumn,
            ViewModel.CurrentSortDescending,
            column);
        _bridge.ApplyNativeSort(column, direction);
        UpdateNativeSortHeader(column, direction);
    }

    private void UpdateNativeSortHeader(string? appliedColumn = null, string? appliedDirection = null)
    {
        var column = appliedColumn ?? ViewModel.CurrentSortColumn;
        var direction = appliedColumn is null
            ? (ViewModel.CurrentSortColumn is null ? null : ViewModel.CurrentSortDescending ? "desc" : "asc")
            : appliedDirection;
        _nativeColumnHeader.SetSortState(column, direction);
    }

    private void ScheduleNativeShellColumnConfiguration()
    {
        if (_closed)
        {
            return;
        }

        _nativeColumnApplyTimer.Stop();
        _nativeColumnApplyTimer.Start();
    }

    private void ConfigureNativeShellColumns(bool force = false)
    {
        if (_closed)
        {
            return;
        }

        var widths = _nativeColumnHeader.SnapshotWidths();
        if (!force && _lastAppliedNativeColumnWidths?.SequenceEqual(widths) == true)
        {
            return;
        }

        _lastAppliedNativeColumnWidths = widths;
        _nativeResultsList.SetColumnWidths(widths);
    }

    /// <summary>
    /// ExplorerBrowser creates and pumps native COM windows from OnHandleCreated.
    /// Parenting it while WPF is still raising Loaded can re-enter a suspended
    /// dispatcher layout pass and leave every HWND host at its startup bounds.
    /// Attach only after Loaded has yielded to an idle layout turn.
    /// </summary>
    private void AttachNativeResultsHostAfterLayout()
    {
        if (_closed || _nativeResultsHostAttached)
        {
            return;
        }

        if (NativeResultsContainer.Child is null)
        {
            NativeResultsContainer.Child = _nativeResultsPanel;
        }
        else if (!ReferenceEquals(NativeResultsContainer.Child, _nativeResultsPanel))
        {
            throw new InvalidOperationException("The native result host is already parented by another view.");
        }
        _nativeResultsHostAttached = true;
        _nativeShellFailurePanel.BringToFront();
    }

    private void NativeShellResultsOnReady(object? sender, EventArgs e)
    {
        void ApplyReady()
        {
            _nativeShellFailurePanel.Visible = false;
            _nativeShellStatusRetryButton.Visible = false;
            QueueNativeShellSnapshot(force: true);
        }

        if (Dispatcher.CheckAccess())
        {
            ApplyReady();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)ApplyReady);
        }
    }

    /// <summary>
    /// A session or population failure is not a background-only diagnostic:
    /// without a visible native error surface the result area can remain
    /// blank while the user has no way to request another coherent snapshot.
    /// This path intentionally does not retry automatically; the retry button
    /// is bounded by an explicit user action.
    /// </summary>
    private void ShowNativeShellFailure(string stage, Exception exception)
    {
        AppStartupDiagnostics.Record(stage, exception);

        void ShowFailure()
        {
            if (_closed)
            {
                return;
            }

            _nativeShellFailureMessage.Text =
                "原生文件视图暂不可用。请点击“重试”；若仍失败，请关闭后重新打开软件。";
            _nativeShellFailurePanel.Visible = true;
            _nativeShellFailurePanel.BringToFront();
            _nativeStatusText.Text = "原生文件视图初始化失败。";
            _nativeShellStatusRetryButton.Visible = true;
        }

        if (Dispatcher.CheckAccess())
        {
            ShowFailure();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)ShowFailure);
        }
    }

    private void RetryNativeShellView()
    {
        if (_closed || _nativeShellShutdownStarted)
        {
            return;
        }

        ViewModel.RetryConnectionCommand.Execute(null);
        _nativeShellFailurePanel.Visible = false;
        _nativeShellStatusRetryButton.Visible = false;
        // The virtual list has no Shell host to recreate: a retry simply
        // re-requests one coherent snapshot of the current query.
        _nativeShellRequestedSnapshotKey = null;
        _nativeShellSeededSnapshotKey = null;
        QueueNativeShellSnapshot(force: true);
    }

    private void RetryNativeResultsHost()
    {
        if (_closed)
        {
            return;
        }

        if (_nativeResultsHostAttached)
        {
            RetryNativeShellView();
            return;
        }

        _nativeStatusText.Text = "正在重新挂载原生文件视图…";
        _nativeShellStatusRetryButton.Visible = false;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, (Action)(() =>
        {
            try
            {
                AttachNativeResultsHostAfterLayout();
            }
            catch (Exception exception)
            {
                ShowNativeShellFailure("native-shell-results-host-reattach", exception);
            }
        }));
    }

    private void ViewModelOnResultsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Reset)
        {
            return;
        }

        UpdateNativeSortHeader();
        if (TryApplyImmediateForegroundPage())
        {
            return;
        }
        QueueNativeShellSnapshot();
    }

    /// <summary>
    /// Renders page 0 directly from <see cref="MainViewModel.Results"/> with
    /// zero debounce latency. When all hits fit in page 0, this completely
    /// eliminates the second SQLite round-trip; when more pages exist, it
    /// seeds the trailing all-pages session at the next offset so page 0 is
    /// neither re-queried nor cleared.
    /// </summary>
    private bool TryApplyImmediateForegroundPage()
    {
        if (_closed || _nativeShellShutdownStarted || !_nativeResultsList.IsReady ||
            !IsVisible || WindowState == WindowState.Minimized ||
            ViewModel.ResultBaseOffset != 0)
        {
            return false;
        }

        var snapshotKey = CreateNativeShellSnapshotKey();
        var sameRequestedQuery = string.Equals(snapshotKey, _nativeShellRequestedSnapshotKey, StringComparison.Ordinal);
        if (sameRequestedQuery && ViewModel.HasMoreResults)
        {
            // A background index revision updated a large multi-page result set
            // while the user's query stayed unchanged. Re-crawl smoothly from
            // offset 0 rather than flashing the 5,000+ row list down to 120.
            _nativeShellRequestedSnapshotKey = null;
            _nativeShellSeededSnapshotKey = null;
            return false;
        }

        var source = ViewModel.Results;
        var rows = new List<NativeResultRow>(source.Count);
        var seenPaths = new List<string>(source.Count);
        var dedupe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in source)
        {
            var hit = item.Hit;
            if (string.IsNullOrWhiteSpace(hit.FullPath) || !dedupe.Add(hit.FullPath))
            {
                continue;
            }
            seenPaths.Add(hit.FullPath);
            rows.Add(new NativeResultRow(
                hit.FullPath,
                hit.Kind,
                hit.MatchedProperty,
                hit.MatchedValue,
                hit.OriginConfiguration));
        }

        var hasActiveQuery = !string.IsNullOrWhiteSpace(ViewModel.SearchText);
        Interlocked.Increment(ref _nativeShellGeneration);
        _nativeShellPagingCancellation?.Cancel();
        SetNativeShellAvailabilityNotice(null);
        _nativeResultsList.ReplaceRows(rows, hasActiveQuery);

        if (!ViewModel.HasMoreResults)
        {
            _nativeShellDebounceTimer.Stop();
            _nativeShellRequestedSnapshotKey = snapshotKey;
            _nativeShellSeededSnapshotKey = null;
            _nativeShellSeededPaths = null;
            Interlocked.Exchange(ref _nativeShellPageResetCount, 0);
            Interlocked.Exchange(ref _nativeShellUnavailableRetryScheduled, 0);
            // Results.ReplaceAll runs inside SearchAsync before IsBusy drops,
            // and transient/unavailable snapshots never reach ReplaceAll, so a
            // final empty page here is authoritative: show the empty text.
            _nativeResultsList.EmptyText = rows.Count == 0
                ? AppUiText.Get(ViewModel.UiLanguageEffective, "native.emptyResults")
                : null;
            return true;
        }

        _nativeResultsList.EmptyText = null;
        _nativeShellRequestedSnapshotKey = null;
        _nativeShellSeededSnapshotKey = snapshotKey;
        _nativeShellSeededOffset = Math.Max(rows.Count, ViewModel.LoadedResultCount);
        _nativeShellSeededRevision = ViewModel.CurrentPageRevision;
        _nativeShellSeededFingerprint = ViewModel.CurrentPageFingerprint;
        _nativeShellSeededPaths = seenPaths.ToArray();
        return false;
    }

    private void ViewModelOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.StatusText) or
            nameof(MainViewModel.ResultSummary) or
            nameof(MainViewModel.IndexProgress))
        {
            RefreshNativeStatus();
        }

    }

    /// <summary>
    /// The visible web toolbar query is mirrored into an independent immutable
    /// Broker paging session.  It is intentionally not based on
    /// RequestResultWindow/ResultBaseOffset: those APIs own the interactive
    /// Web query and impose its window limit, whereas Shell receives every
    /// Broker page until the result set is exhausted.
    /// </summary>
    private void QueueNativeShellSnapshot(bool force = false)
    {
        if (_closed || _nativeShellShutdownStarted || !_nativeResultsList.IsReady)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() => QueueNativeShellSnapshot(force)));
            return;
        }

        // A hidden or minimized window must not drive Explorer repopulation.
        // The restore path re-queues once so a requery committed while hidden
        // is not lost.
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            return;
        }

        if (force)
        {
            // Retry paths already waited a bounded delay; dispatch immediately
            // while preserving the single-flight marker.
            if (Interlocked.Exchange(ref _nativeShellRefreshQueued, 1) != 0)
            {
                return;
            }
            _nativeShellDebounceTimer.Stop();
            Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
            {
                Interlocked.Exchange(ref _nativeShellRefreshQueued, 0);
                if (!_closed && !_nativeShellShutdownStarted && _nativeResultsList.IsReady)
                {
                    StartNativeShellSnapshot(force: true);
                }
            }));
            return;
        }

        // Trailing debounce: every new committed result page restarts the
        // quiet window, so only the stable final query triggers the all-pages
        // Shell crawl.
        _nativeShellDebounceTimer.Stop();
        _nativeShellDebounceTimer.Start();
    }

    private void NativeShellDebounceTimerOnTick(object? sender, EventArgs e)
    {
        _nativeShellDebounceTimer.Stop();
        if (_closed || _nativeShellShutdownStarted || !_nativeResultsList.IsReady)
        {
            return;
        }
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            return;
        }
        StartNativeShellSnapshot(force: false);
    }

    private void StartNativeShellSnapshot(bool force)
    {
        var snapshotKey = CreateNativeShellSnapshotKey();
        if (!force && string.Equals(snapshotKey, _nativeShellRequestedSnapshotKey, StringComparison.Ordinal))
        {
            return;
        }

        if (!string.Equals(snapshotKey, _nativeShellRequestedSnapshotKey, StringComparison.Ordinal))
        {
            Interlocked.Exchange(ref _nativeShellPageResetCount, 0);
            Interlocked.Exchange(ref _nativeShellUnavailableRetryScheduled, 0);
        }

        var useSeededFirstPage = !force &&
                                 string.Equals(snapshotKey, _nativeShellSeededSnapshotKey, StringComparison.Ordinal) &&
                                 _nativeShellSeededOffset > 0 &&
                                 _nativeResultsList.RowCount > 0;
        var initialOffset = useSeededFirstPage ? _nativeShellSeededOffset : 0;
        var initialRevision = useSeededFirstPage ? _nativeShellSeededRevision : null;
        var initialFingerprint = useSeededFirstPage ? _nativeShellSeededFingerprint : null;
        var alreadySeenPaths = useSeededFirstPage ? _nativeShellSeededPaths : null;
        _nativeShellSeededSnapshotKey = null;
        _nativeShellSeededPaths = null;

        _nativeShellRequestedSnapshotKey = snapshotKey;
        var generation = Interlocked.Increment(ref _nativeShellGeneration);
        _nativeResultsList.EmptyText = null;
        _nativeShellPagingCancellation?.Cancel();
        _nativeShellPagingCancellation?.Dispose();
        _nativeShellPagingCancellation = CancellationTokenSource.CreateLinkedTokenSource(_nativeShellLifetime.Token);

        var hasActiveQuery = !string.IsNullOrWhiteSpace(ViewModel.SearchText);
        NativeShellSearchSession session;
        try
        {
            session = ViewModel.CreateNativeShellSearchSession(
                generation,
                initialOffset,
                initialRevision,
                initialFingerprint,
                alreadySeenPaths);
        }
        catch (Exception exception)
        {
            ShowNativeShellFailure("native-shell-session", exception);
            return;
        }

        _ = PopulateNativeShellAsync(
            session,
            generation,
            replaceFirstPage: !useSeededFirstPage,
            hasActiveQuery,
            _nativeShellPagingCancellation.Token);
    }

    private async Task PopulateNativeShellAsync(
        NativeShellSearchSession session,
        long generation,
        bool replaceFirstPage,
        bool hasActiveQuery,
        CancellationToken cancellationToken)
    {
        var replace = replaceFirstPage;
        var populationWatch = System.Diagnostics.Stopwatch.StartNew();
        var firstPageApplied = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var page = await session.ReadNextPageAsync(cancellationToken).ConfigureAwait(false);
                if (generation != Interlocked.Read(ref _nativeShellGeneration))
                {
                    return;
                }

                if (page.Reset)
                {
                    // The Broker revision moved between pages.  Do not mix two
                    // generations in the Shell. A moving metadata index can
                    // cause several such revisions in succession, so restart
                    // only through the bounded, delayed path below rather
                    // than looping from page zero on every callback.
                    ScheduleNativeShellPageResetRetry();
                    return;
                }

                if (page.TemporarilyUnavailable)
                {
                    // Keep the last coherent Explorer view rather than
                    // replacing it with a transient empty Broker snapshot.
                    // A single low-frequency retry prevents an initial blank
                    // view from staying permanent without producing a busy
                    // reconnect loop.
                    SetNativeShellAvailabilityNotice("搜索服务暂时不可用，正在稍后重试。");
                    ScheduleNativeShellUnavailableRetry();
                    return;
                }

                Interlocked.Exchange(ref _nativeShellUnavailableRetryScheduled, 0);
                SetNativeShellAvailabilityNotice(null);

                var rows = new NativeResultRow[page.MatchEntries.Count];
                for (var index = 0; index < rows.Length; index++)
                {
                    rows[index] = NativeResultRow.From(page.MatchEntries[index]);
                }
                var replacePage = replace;
                var hasMore = page.HasMore;
                var applied = await Dispatcher.InvokeAsync(() =>
                {
                    if (_closed || generation != Interlocked.Read(ref _nativeShellGeneration))
                    {
                        return false;
                    }

                    if (replacePage)
                    {
                        _nativeResultsList.ReplaceRows(rows, hasActiveQuery);
                    }
                    else
                    {
                        _nativeResultsList.AppendRows(rows);
                    }
                    _nativeResultsList.EmptyText = !hasMore && _nativeResultsList.RowCount == 0
                        ? AppUiText.Get(ViewModel.UiLanguageEffective, "native.emptyResults")
                        : null;
                    return true;
                }, DispatcherPriority.Background).Task.ConfigureAwait(false);
                if (!applied || generation != Interlocked.Read(ref _nativeShellGeneration))
                {
                    return;
                }
                if (!firstPageApplied)
                {
                    firstPageApplied = true;
                    SearchPerformanceDiagnostics.RecordNativeShellPhase(
                        generation, "native-first-page", populationWatch.Elapsed.TotalMilliseconds, rows.Length);
                }

                replace = false;
                if (!page.HasMore)
                {
                    Interlocked.Exchange(ref _nativeShellPageResetCount, 0);
                    SearchPerformanceDiagnostics.RecordNativeShellPhase(
                        generation, "native-complete", populationWatch.Elapsed.TotalMilliseconds, rows.Length);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A newer foreground query replaced this Shell generation.
        }
        catch (Exception exception)
        {
            // A stale/cancelled generation must not cover a newer coherent
            // Explorer view with an error.  For the active generation, do
            // not silently leave an empty result area: show the same native
            // failure surface used for Shell initialization and offer one
            // explicit retry rather than introducing a background loop.
            if (!cancellationToken.IsCancellationRequested &&
                generation == Interlocked.Read(ref _nativeShellGeneration))
            {
                ShowNativeShellFailure("native-shell-population", exception);
            }
        }
        finally
        {
            session.Dispose();
        }
    }

    private string CreateNativeShellSnapshotKey() => string.Join('\u001f',
        // Do not include the foreground result-set identity or Broker page
        // revision here.  Background indexing changes those values while the
        // user has not changed their query; treating them as a new Shell query
        // restarts every all-pages crawl from offset zero.
        ViewModel.SearchText.Trim(),
        ViewModel.SelectedMode.Value,
        ViewModel.CurrentScope.Kind,
        ViewModel.CurrentScope.RootPath ?? string.Empty,
        ViewModel.CurrentSortColumn ?? string.Empty,
        ViewModel.CurrentSortDescending);

    private void ScheduleNativeShellPageResetRetry()
    {
        var resetCount = Interlocked.Increment(ref _nativeShellPageResetCount);
        if (resetCount > 3 || Interlocked.Exchange(ref _nativeShellPageResetRetryScheduled, 1) != 0)
        {
            if (resetCount > 3)
            {
                AppStartupDiagnostics.Record(
                    "native-shell-page-reset",
                    new InvalidOperationException("The Broker index changed repeatedly while native Shell results were being populated."));
            }
            return;
        }

        _ = RetryNativeShellAfterDelayAsync(
            TimeSpan.FromMilliseconds(250 * Math.Pow(2, resetCount - 1)),
            clearPageResetSchedule: true);
    }

    private void ScheduleNativeShellUnavailableRetry()
    {
        if (Interlocked.Exchange(ref _nativeShellUnavailableRetryScheduled, 1) != 0)
        {
            return;
        }

        _ = RetryNativeShellAfterDelayAsync(TimeSpan.FromSeconds(2), clearPageResetSchedule: false);
    }

    private async Task RetryNativeShellAfterDelayAsync(TimeSpan delay, bool clearPageResetSchedule)
    {
        try
        {
            await Task.Delay(delay, _nativeShellLifetime.Token).ConfigureAwait(false);
            if (_closed || _nativeShellShutdownStarted)
            {
                return;
            }

            await Dispatcher.InvokeAsync(() => QueueNativeShellSnapshot(force: true), DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (_nativeShellLifetime.IsCancellationRequested)
        {
        }
        finally
        {
            if (clearPageResetSchedule)
            {
                Interlocked.Exchange(ref _nativeShellPageResetRetryScheduled, 0);
            }
            else
            {
                // The retry is deliberately one-shot for this stable query.
                // A new committed foreground result page resets this marker.
            }
        }
    }

    /// <summary>Re-localizes native surfaces (column header, result rows, status bar, title).</summary>
    private void ApplyUiLanguage()
    {
        var language = ViewModel.UiLanguageEffective;
        _nativeColumnHeader.ApplyLanguage(ViewModel.UiLanguageEffective);
        _nativeResultsList.ApplyLanguage(language);
        _nativeStatusPanel.ApplyLanguage(language);
        Title = AppUiText.Get(language, "product.title");
        if (_preferencesWindow is not null)
        {
            _preferencesWindow.Title = AppUiText.Get(language, "window.settingsTitle");
        }
        if (!string.IsNullOrEmpty(_nativeResultsList.EmptyText))
        {
            _nativeResultsList.EmptyText = AppUiText.Get(language, "native.emptyResults");
        }
    }

    private void ViewModelOnUiLanguageChanged()
    {
        if (_closed)
        {
            return;
        }
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)ApplyUiLanguage);
    }

    private void RefreshNativeStatus()
    {
        if (_closed)
        {
            return;
        }

        SetTextIfChanged(_nativeStatusText, _nativeShellAvailabilityNotice ?? ViewModel.StatusText);
        SetTextIfChanged(_nativeProgressText, ViewModel.IndexProgress.Label);
        SetTextIfChanged(_nativeResultCountText, ViewModel.ResultSummary);
    }

    private static void SetTextIfChanged(Forms.Label label, string? value)
    {
        value ??= string.Empty;
        if (!string.Equals(label.Text, value, StringComparison.Ordinal))
        {
            label.Text = value;
        }
    }

    private void SetNativeShellAvailabilityNotice(string? notice)
    {
        void Apply()
        {
            _nativeShellAvailabilityNotice = notice;
            RefreshNativeStatus();
        }

        if (Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)Apply);
        }
    }

    /// <summary>
    /// Stops native result population before the window closes. The virtual
    /// list owns no cross-apartment Shell worker, so there is no asynchronous
    /// teardown handshake to await.
    /// </summary>
    private Task<bool> ShutdownNativeShellAsync()
    {
        _nativeShellShutdownStarted = true;
        _nativeShellDebounceTimer.Stop();
        _nativeShellPagingCancellation?.Cancel();
        return Task.FromResult(true);
    }

    internal void ApplyLoadedSettings(AppSettings settings)
    {
        if (_closed)
        {
            return;
        }
        _nativeColumnHeader.SetRatios(settings.NormalizedNativeShellColumnRatios);
        ScheduleNativeShellColumnConfiguration();
        ViewModel.ApplyLoadedSettings(settings);
        ApplyUiLanguage();
        _bridge.PublishState();
    }

    public void ApplyFolderScope(string path)
    {
        ViewModel.ApplyFolderScope(path);
        RestoreFromTray();
        if (_webView is { IsReady: true })
        {
            _webView.PostMessage("focusSearch", new { selectAll = true });
        }
    }

    private async void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (Interlocked.Exchange(ref _loadedInitializationStarted, 1) != 0)
        {
            return;
        }

        var startTask = ViewModel.StartAsync();
        var initialStatusTask = RefreshRuntimeStatusAsync();
        _statusTimer.Start();
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        try
        {
            AttachNativeResultsHostAfterLayout();
        }
        catch (Exception exception)
        {
            ShowNativeShellFailure("native-shell-results-host-attach", exception);
        }
        try
        {
            if (_webView is not null)
            {
                await _webView.InitializeAsync();
            }
        }
        catch (Exception)
        {
            // CompositionWebViewHost owns the native, readable runtime failure surface.
        }
        try
        {
            await startTask;
        }
        catch (Exception exception) when (AppBootstrapFailurePolicy.IsRecoverable(exception))
        {
            AppStartupDiagnostics.Record("main-start", exception);
            // Search startup is optional to the native/WebView shell.  Keeping the
            // window alive lets Retry and the readable runtime surface remain usable.
        }
        await initialStatusTask;
        RefreshNativeStatus();
        QueueNativeShellSnapshot();
        ViewModel.WakeBrokerOnce();
    }

    /// <summary>
    /// Recreates the toolbar WebView after a long-hide teardown. The page
    /// hydrates its query/mode/scope from the bridge state published on the
    /// ready handshake, so nothing the user typed is lost.
    /// </summary>
    private void EnsureToolbarWebView(bool initialize)
    {
        if (_closed || _webView is not null)
        {
            return;
        }

        _webView = new CompositionWebViewHost(new WebViewHostOptions
        {
            View = WebUiView.MainToolbar,
            Language = ViewModel.UiLanguageEffective,
            RuntimeConfiguration = WebViewRuntimeConfiguration.Evergreen,
        });
        WebToolbarContainer.Child = _webView;
        _webView.MessageReceived += WebViewOnMessageReceived;
        _webView.MessageRejected += WebViewOnMessageRejected;
        _webView.RuntimeUnavailable += WebViewOnRuntimeUnavailable;
        if (initialize)
        {
            // The constructor path defers initialization to the Loaded event;
            // only the post-teardown recreation starts it here.
            _ = InitializeToolbarWebViewAsync(_webView);
        }
    }

    private static async Task InitializeToolbarWebViewAsync(CompositionWebViewHost webView)
    {
        try
        {
            await webView.InitializeAsync();
        }
        catch (Exception)
        {
            // CompositionWebViewHost owns the native, readable runtime failure
            // surface; keep the window alive for Retry either way.
        }
    }

    /// <summary>
    /// Destroys the toolbar WebView while the window stays hidden in the tray
    /// past the idle threshold. The resident tray state then carries no
    /// renderer tree at all; restore recreates it on demand.
    /// </summary>
    private void TearDownToolbarWebViewForLongHide()
    {
        if (_closed || _webView is null)
        {
            return;
        }

        var webView = _webView;
        _webView = null;
        WebToolbarContainer.Child = null;
        webView.MessageReceived -= WebViewOnMessageReceived;
        webView.MessageRejected -= WebViewOnMessageRejected;
        webView.RuntimeUnavailable -= WebViewOnRuntimeUnavailable;
        try
        {
            webView.Dispose();
        }
        catch (Exception exception)
        {
            AppStartupDiagnostics.Record("toolbar-webview-teardown", exception);
        }
        ScheduleWorkingSetTrim();
    }

    private void BridgeOnStateReady(object state)
    {
        if (!_closed && _webView is { IsReady: true })
        {
            _webView.PostMessage("state", state);
        }
    }

    private void BridgeOnPreferencesStateReady(object preferences)
    {
        // The preferences window is a distinct, short-lived WebView with no
        // result surface. Include the effective UI language alongside the small
        // { preferences } payload so saving a new language re-renders the open
        // preferences dialog immediately without serializing the result table.
        if (!_closed && _preferencesWebView is { IsReady: true } target)
        {
            target.PostMessage("state", new { language = ViewModel.UiLanguageEffective, preferences });
        }
    }

    private void BridgeOnFileDragArmed(FileDragArmRequest request)
    {
        if (_closed)
        {
            return;
        }

        // WebMessageReceived is a WebView2 callback. Post only the arm state to
        // the next input turn; CompositionWebViewHost starts OLE later from its
        // raw mouse path once the same held gesture crosses DragSize.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, (Action)(() =>
        {
            if (_closed)
            {
                return;
            }

            _webView?.QueueShellFileDragArm(request.GestureId, request.Path);
        }));
    }

    private void WebViewOnMessageReceived(object? sender, ValidatedWebMessageEventArgs e)
    {
        void Dispatch()
        {
            if (string.Equals(e.Message.Type, "preferences.open", StringComparison.Ordinal))
            {
                OpenPreferencesWindow();
                return;
            }

            _bridge.HandleMessage(e.Message.Type, e.Message.Payload);
            if (string.Equals(e.Message.Type, "ready", StringComparison.Ordinal) &&
                _webView is { IsReady: true })
            {
                _webView.PostMessage("focusSearch", new { selectAll = false });
            }
        }
        if (Dispatcher.CheckAccess())
        {
            Dispatch();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)Dispatch);
        }
    }

    /// <summary>
    /// Opens settings in a separate composition WebView.  Keeping it outside
    /// the toolbar prevents the old modal from clipping the query field and
    /// keeps the Shell result host independent from preference rendering.
    /// </summary>
    private async void OpenPreferencesWindow()
    {
        if (_closed)
        {
            return;
        }

        if (_preferencesWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        // A previous instance is already in its synchronous WPF close path.
        // Its Closed callback will release the host before the user can open a
        // fresh settings window, avoiding two preferences WebViews at once.
        if (_preferencesWindow is not null)
        {
            return;
        }

        var preferencesWebView = new CompositionWebViewHost(new WebViewHostOptions
        {
            View = WebUiView.Preferences,
            Language = ViewModel.UiLanguageEffective,
            RuntimeConfiguration = WebViewRuntimeConfiguration.Evergreen,
        });
        var formsHost = new System.Windows.Forms.Integration.WindowsFormsHost
        {
            Child = preferencesWebView,
        };
        var window = new Window
        {
            Title = AppUiText.Get(ViewModel.UiLanguageEffective, "window.settingsTitle"),
            Owner = this,
            Width = 760,
            Height = 620,
            MinWidth = 620,
            MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = System.Windows.Media.Brushes.White,
            Content = formsHost,
        };

        _preferencesWindow = window;
        _preferencesWebView = preferencesWebView;
        preferencesWebView.MessageReceived += PreferencesWebViewOnMessageReceived;
        preferencesWebView.MessageRejected += PreferencesWebViewOnMessageRejected;
        preferencesWebView.RuntimeUnavailable += PreferencesWebViewOnRuntimeUnavailable;
        window.Closing += PreferencesWindowOnClosing;
        window.Closed += PreferencesWindowOnClosed;
        window.Show();

        try
        {
            await preferencesWebView.InitializeAsync();
        }
        catch (Exception exception)
        {
            // CompositionWebViewHost paints its own readable runtime fault.
            // Preserve the independent settings window so the fault remains
            // actionable rather than tearing down the caller's main window.
            AppStartupDiagnostics.Record("preferences-webview", exception);
        }
    }

    private void PreferencesWebViewOnMessageReceived(object? sender, ValidatedWebMessageEventArgs e)
    {
        void Dispatch()
        {
            if (_closed || !ReferenceEquals(sender, _preferencesWebView))
            {
                return;
            }

            _bridge.HandleMessage(e.Message.Type, e.Message.Payload);

            // The standalone page may emit preferences.open before its own
            // ready event.  Reopen once the host is ready so the same bridge
            // operation always publishes a state payload to this window.
            if (string.Equals(e.Message.Type, "ready", StringComparison.Ordinal))
            {
                _bridge.OpenPreferences();
            }
            else if (string.Equals(e.Message.Type, "preferences.close", StringComparison.Ordinal))
            {
                ClosePreferencesWindow(notifyBridge: false);
            }
        }

        if (Dispatcher.CheckAccess())
        {
            Dispatch();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)Dispatch);
        }
    }

    private void PreferencesWebViewOnMessageRejected(object? sender, WebMessageRejectedEventArgs e)
    {
        AppWebUiDiagnostics.RecordRejection(e);
    }

    private void PreferencesWebViewOnRuntimeUnavailable(object? sender, WebViewRuntimeUnavailableEventArgs e)
    {
        AppWebUiDiagnostics.RecordFault("preferences", e);
        ViewModel.RecordSettingsUiFailure(e.Exception ?? new InvalidOperationException(e.Message));
    }

    private void PreferencesWindowOnClosing(object? sender, CancelEventArgs e)
    {
        if (!_preferencesWindowClosing)
        {
            CloseBridgePreferences();
        }

        _preferencesWindowClosing = true;
    }

    private void PreferencesWindowOnClosed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _preferencesWindow))
        {
            return;
        }

        var preferences = _preferencesWebView;
        _preferencesWindow = null;
        _preferencesWebView = null;
        _preferencesWindowClosing = false;
        if (preferences is not null)
        {
            preferences.MessageReceived -= PreferencesWebViewOnMessageReceived;
            preferences.MessageRejected -= PreferencesWebViewOnMessageRejected;
            preferences.RuntimeUnavailable -= PreferencesWebViewOnRuntimeUnavailable;
            preferences.Dispose();
        }
    }

    private void ClosePreferencesWindow(bool notifyBridge)
    {
        var window = _preferencesWindow;
        if (window is null)
        {
            if (notifyBridge)
            {
                CloseBridgePreferences();
            }
            return;
        }

        if (notifyBridge)
        {
            CloseBridgePreferences();
        }

        _preferencesWindowClosing = true;
        window.Close();
    }

    private void CloseBridgePreferences()
    {
        using var document = JsonDocument.Parse("{}");
        _bridge.HandleMessage("preferences.close", document.RootElement);
    }

    private void WebViewOnRuntimeUnavailable(object? sender, WebViewRuntimeUnavailableEventArgs e)
    {
        AppWebUiDiagnostics.RecordFault("toolbar", e);
        ViewModel.RecordSettingsUiFailure(e.Exception ?? new InvalidOperationException(e.Message));
    }

    private void WebViewOnMessageRejected(object? sender, WebMessageRejectedEventArgs e)
    {
        AppWebUiDiagnostics.RecordRejection(e);
                ViewModel.ReportFileActionFailure(AppUiText.F(ViewModel.UiLanguageEffective, "ui.requestRejected", e.Reason));
    }

    private async void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (_trayLifetime.OnWindowClosing() == TrayCloseDisposition.Hide)
        {
            e.Cancel = true;
            // Closing to the tray must take the same power-saving path as an
            // explicit hide: pause Broker monitoring, suspend WebView2, arm
            // the idle teardown and trim the working set.
            HideToTray();
            HiddenToTray?.Invoke();
            return;
        }
        if (_closeFlushCompleted)
        {
            return;
        }
        e.Cancel = true;
        if (_closeFlushStarted)
        {
            return;
        }
        _closeFlushStarted = true;
        var closeReady = false;
        try
        {
            // The ExplorerBrowser owns an MTA Shell proxy.  Its explicit
            // BeginShutdown/ShutdownAsync handshake must complete while this
            // Window HWND is still alive; tray hiding deliberately does not
            // reach this path.
            if (!await ShutdownNativeShellAsync())
            {
                return;
            }
            ClosePreferencesWindow(notifyBridge: true);
            await _bridge.FlushColumnPersistenceAsync(TimeSpan.FromSeconds(3));
            _nativeColumnPersistenceTimer.Stop();
            var finalSettings = ViewModel.UpdateNativeShellColumnRatiosInMemory(
                _nativeColumnHeader.SnapshotRatios());
            var settingsShutdown = await _settingsSaver.FlushLatestAndStopAsync(
                finalSettings,
                TimeSpan.FromSeconds(3));
            if (settingsShutdown.Persistence.Error is not null)
            {
                await ViewModel.ReportSettingsPersistenceFailureAsync(
                    settingsShutdown.Persistence.Error);
            }
            else if (!settingsShutdown.Persistence.Saved)
            {
                await ViewModel.ReportSettingsPersistenceFailureAsync(
                    new InvalidOperationException("Latest native column ratios were not saved before close."));
            }
            if (!settingsShutdown.WorkerStopped)
            {
                await ViewModel.ReportSettingsPersistenceFailureAsync(
                    new TimeoutException("Settings persistence worker did not stop before close."));
            }
            closeReady = true;
        }
        catch (Exception exception)
        {
            await ViewModel.ReportSettingsPersistenceFailureAsync(exception);
            closeReady = true;
        }
        if (!closeReady)
        {
            // Keep the owner HWND and the ExplorerBrowser alive.  A later
            // user Exit retries the same BeginShutdown completion task;
            // disposing now would reintroduce the cross-apartment crash.
            _closeFlushStarted = false;
            return;
        }

        await ViewModel.DrainSettingsDiagnosticsAsync(TimeSpan.FromSeconds(1));
        _closeFlushCompleted = true;
        Close();
    }

    internal void RestoreFromTray()
    {
        if (_closed) return;
        _trayLifetime.Restore();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        _webViewIdleTeardownTimer.Stop();
        EnsureToolbarWebView(initialize: true);
        _webView?.ResumeFromHiddenWindow();
        _webView?.ResumeInput();
        _statusTimer.Start();
        ViewModel.ResumeBrokerMonitoring();
        ViewModel.WakeBrokerOnce();
        _ = RefreshRuntimeStatusAsync();
        // A requery may have committed while hidden and queueing was skipped;
        // the snapshot-key dedupe makes this a no-op for unchanged queries.
        QueueNativeShellSnapshot();
        Activate();
        Topmost = true;
        Topmost = false;
        if (_webView is { IsReady: true }) _webView.PostMessage("focusSearch", new { selectAll = false });
    }

    internal void HideToTray()
    {
        if (!_closed)
        {
            // A hidden window drives neither Explorer repopulation nor the
            // Broker monitor cadence; RestoreFromTray resumes both.
            ViewModel.PauseBrokerMonitoring();
            _nativeShellDebounceTimer.Stop();
            _trayLifetime.Hide();
            SuspendInputAndHide();
            // Tray residency is the long-lived state of this app: release the
            // WebView2 renderer memory and trim our own working set. The
            // restore path resumes both before the window is shown again.
            _webView?.SuspendForHiddenWindow();
            _webViewIdleTeardownTimer.Stop();
            _webViewIdleTeardownTimer.Start();
            ScheduleWorkingSetTrim();
        }
    }

    /// <summary>
    /// Best-effort working-set trim of THIS process only after hiding to tray.
    /// Restore repages through soft faults, which stays imperceptible while
    /// the window is not visible; no other process is ever touched.
    /// </summary>
    private void ScheduleWorkingSetTrim()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)(() =>
        {
            if (_closed)
            {
                return;
            }
            try
            {
                // (IntPtr)(-1) is the current-process pseudo-handle; (-1, -1)
                // asks the memory manager to trim the working set now.
                _ = SetProcessWorkingSetSize((IntPtr)(-1), (IntPtr)(-1), (IntPtr)(-1));
            }
            catch
            {
                // Trimming is optional and must never affect hiding.
            }
        }));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);

    private void MainWindow_OnStateChanged(object? sender, EventArgs e)
    {
        if (_closed)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            _webView?.SuspendInput();
            _statusTimer.Stop();
        }
        else if (IsVisible)
        {
            _webViewIdleTeardownTimer.Stop();
            EnsureToolbarWebView(initialize: true);
            _webView?.ResumeFromHiddenWindow();
            _webView?.ResumeInput();
            ViewModel.WakeBrokerOnce();
            _statusTimer.Start();
            _ = RefreshRuntimeStatusAsync();
            // A requery committed while minimized skipped list population.
            QueueNativeShellSnapshot();
        }
    }

    private void SuspendInputAndHide()
    {
        try
        {
            _webView?.SuspendInput();
            _statusTimer.Stop();
        }
        finally
        {
            Hide();
        }
    }

    internal void RefreshCacheFromTray() => ViewModel.RefreshIndexCommand.Execute(null);

    internal void RequestProcessExit()
    {
        if (_closed) return;
        _trayLifetime.RequestExit();
        Close();
    }

    private void MainWindow_OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        ClosePreferencesWindow(notifyBridge: false);
        _statusTimer.Stop();
        _nativeColumnApplyTimer.Stop();
        _nativeColumnPersistenceTimer.Stop();
        _webViewIdleTeardownTimer.Stop();
        _nativeShellDebounceTimer.Stop();
        StateChanged -= MainWindow_OnStateChanged;
        ViewModel.UiLanguageChanged -= ViewModelOnUiLanguageChanged;
        ViewModel.Results.CollectionChanged -= ViewModelOnResultsCollectionChanged;
        ViewModel.PropertyChanged -= ViewModelOnPropertyChanged;
        _bridge.StateReady -= BridgeOnStateReady;
        _bridge.PreferencesStateReady -= BridgeOnPreferencesStateReady;
        _bridge.FileDragArmed -= BridgeOnFileDragArmed;
        _bridge.Dispose();
        if (_webView is not null)
        {
            _webView.MessageReceived -= WebViewOnMessageReceived;
            _webView.MessageRejected -= WebViewOnMessageRejected;
            _webView.RuntimeUnavailable -= WebViewOnRuntimeUnavailable;
            _webView.Dispose();
        }
        _nativeResultsList.HandleCreated -= NativeShellResultsOnReady;
        _nativeResultsList.ActionRequested -= NativeResultsListOnActionRequested;
        _nativeShellPagingCancellation?.Cancel();
        _nativeShellPagingCancellation?.Dispose();
        _nativeShellLifetime.Cancel();
        _nativeShellLifetime.Dispose();
        _nativeResultsList.Dispose();
        ViewModel.Dispose();
    }

    private void Window_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            if (_webView is { IsReady: true })
            {
                _webView.PostMessage("focusSearch", new { selectAll = true });
            }
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.OemComma)
        {
            OpenPreferencesWindow();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            ViewModel.SearchText = string.Empty;
            if (_webView is { IsReady: true })
            {
                _webView.PostMessage("focusSearch", new { selectAll = false });
            }
            e.Handled = true;
        }
    }

    private async Task RefreshRuntimeStatusAsync()
    {
        if (_statusRefreshRunning)
        {
            return;
        }
        _statusRefreshRunning = true;
        try
        {
            await ViewModel.RefreshRuntimeStatusAsync();
            RefreshNativeStatus();
        }
        finally
        {
            _statusRefreshRunning = false;
        }
    }
}
