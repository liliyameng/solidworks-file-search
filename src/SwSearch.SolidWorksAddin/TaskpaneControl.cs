using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using SolidWorks.Interop.sldworks;
using SwSearch.WebUi;

namespace SwSearch.SolidWorksAddin
{
    /// <summary>
    /// SOLIDWORKS owns this HWND. WebView2 renders only the compact Library
    /// search toolbar. ExplorerBrowser owns the results, Shell verbs and OLE
    /// drag/drop for the original files.
    /// </summary>
    internal sealed class TaskpaneControl : UserControl
    {
        private const int InitialPageSize = 200;
        private const int PopulationPageSize = 500;
        private const int ShutdownOwnerRetrySliceMilliseconds = 100;
        private static readonly TimeSpan LibrarySettingsRefreshInterval = TimeSpan.FromSeconds(5);
        private static readonly int[] SupportedKinds = new[] { 0, 1 };

        private readonly TaskpaneCompositionWebViewHost _webHost;
        private readonly ITaskpaneShellResultsTarget _shellResults;
        private readonly Label _statusLabel;
        private readonly LiveSearchCoordinator _searchCoordinator;
        private readonly LiveSearchScheduler _searchScheduler;
        private readonly TaskpaneSearchRequestFactory _requestFactory = new TaskpaneSearchRequestFactory();
        private readonly ISldWorks _swApplication;
        private readonly bool _librarySettingsInjected;
        private TaskpaneLibrarySettings _librarySettings;
        private DateTime _librarySettingsLoadedAtUtc;
        private readonly Func<LiveSearchRequest, CancellationToken, BrokerResponse> _search;
        private readonly BrokerRevisionTracker _revisionTracker = new BrokerRevisionTracker();
        private readonly System.Windows.Forms.Timer _monitorTimer = new System.Windows.Forms.Timer();
        // Hit attribution (matched property name/value) for the focused Shell
        // row. ExplorerBrowser rows are real file-system IShellItems and cannot
        // carry per-query cells, so the taskpane shows them in a compact strip.
        private readonly System.Windows.Forms.Timer _selectionTimer = new System.Windows.Forms.Timer();
        private readonly Label _matchLabel;
        private readonly ToolTip _matchToolTip = new ToolTip();
        private readonly object _matchGate = new object();
        private readonly Dictionary<string, SearchHitDto> _matchByPath =
            new Dictionary<string, SearchHitDto>(StringComparer.OrdinalIgnoreCase);
        private long _matchVersion;
        private long _shownMatchVersion = -1;
        private int _shownFocusedIndex = -2;
        private int _pageResetRefreshCount;
        private readonly object _populationGate = new object();
        private readonly object _shutdownGate = new object();
        private readonly List<Action> _shutdownCallbacks = new List<Action>();
        private readonly ManualResetEvent _shutdownCompletedEvent = new ManualResetEvent(false);
        private readonly ManualResetEvent _shutdownAttemptEvent = new ManualResetEvent(false);

        // Isolation-harness hook only. Production leaves it null.
        internal static Func<WaitHandle[], int, int> ShutdownDispatchWaitForTesting;

        private CancellationTokenSource _populationCancellation = new CancellationTokenSource();
        private bool _populationCancellationOwnedByWorker;
        private Task _populationTask = Task.FromResult(0);
        private LiveSearchRequest _lastAppliedRequest;
        private BrokerStateDto _lastState;
        private long _resultSetGeneration;
        private long _queryRevision;
        private long _loadedCount;
        private long? _totalResultCount;
        private bool _hasMoreResults;
        private bool _connectionFailed;
        private bool _explicitAppExitMarked;
        private bool _monitorRunning;
        private bool _disposing;
        private bool _shutdownStarted;
        private bool _webViewShutdownCompleted;
        private bool _shellShutdownCompleted;
        private bool _shutdownCompleted;
        private bool _parentShutdownInProgress;
        private bool _baseDisposeCompleted;
        private bool _shutdownSucceeded;

        // The taskpane is deliberately fixed to the SOLIDWORKS Design Library.
        private string _searchText = String.Empty;
        private int _searchMode = 3;
        private int _scopeMode = TaskpaneSearchScope.AllMachine;
        private string _scopePath = String.Empty;
        private string _status = "正在连接搜索服务…"; // replaced in the constructor via T("status.connecting")

        // Effective UI language, resolved once per control construction from
        // settings.json ("auto" follows the OS). A language change made in the
        // desktop settings window reaches the task pane the next time this
        // control is created (task pane reopen / SOLIDWORKS restart).
        private readonly string _uiLanguage;

        private string T(string key)
        {
            return TaskpaneUserText.T(_uiLanguage, key);
        }

        internal TaskpaneControl(ISldWorks swApplication)
            : this(swApplication, null, null)
        {
        }

        internal TaskpaneControl(
            ISldWorks swApplication,
            Func<LiveSearchRequest, CancellationToken, BrokerResponse> search)
            : this(swApplication, search, null)
        {
        }

        internal TaskpaneControl(
            ISldWorks swApplication,
            Func<LiveSearchRequest, CancellationToken, BrokerResponse> search,
            TaskpaneLibrarySettings librarySettings)
            : this(swApplication, search, librarySettings, null)
        {
        }

        internal TaskpaneControl(
            ISldWorks swApplication,
            Func<LiveSearchRequest, CancellationToken, BrokerResponse> search,
            TaskpaneLibrarySettings librarySettings,
            ITaskpaneShellResultsTarget shellResults)
        {
            _swApplication = swApplication;
            _uiLanguage = UiLanguage.ResolveEffective(TaskpaneUserText.ReadConfiguredLanguage());
            _status = T("status.connecting");
            _librarySettingsInjected = librarySettings != null;
            _librarySettings = librarySettings ?? TaskpaneLibrarySettings.Load(swApplication);
            _librarySettingsLoadedAtUtc = DateTime.UtcNow;
            _search = search ?? delegate(LiveSearchRequest request, CancellationToken cancellationToken)
            {
                Stopwatch latency = Stopwatch.StartNew();
                try
                {
                    BrokerResponse response = BrokerProtocol.Search(request, cancellationToken);
                    latency.Stop();
                    int resultCount = response == null || response.Hits == null
                        ? 0
                        : response.Hits.Count;
                    int libraryRejectedCount = request == null || request.LibraryRoots == null ||
                                               request.LibraryRoots.Length == 0 || resultCount == 0
                        ? 0
                        : resultCount - TaskpaneLibrarySettings.CountInsideRoots(
                            response.Hits, request.LibraryRoots);
                    AddinDiagnostics.WriteSearchEvent(
                        request,
                        resultCount,
                        libraryRejectedCount,
                        latency.ElapsedMilliseconds,
                        null);
                    return response;
                }
                catch (Exception exception)
                {
                    latency.Stop();
                    AddinDiagnostics.WriteSearchEvent(
                        request, 0, 0, latency.ElapsedMilliseconds, exception);
                    throw;
                }
            };

            _searchCoordinator = new LiveSearchCoordinator(_search);
            _searchCoordinator.Completed += SearchCompleted;
            _searchScheduler = new LiveSearchScheduler(SubmitScheduledSearch, 40);

            _webHost = new TaskpaneCompositionWebViewHost
            {
                Dock = DockStyle.Fill,
                EffectiveUiLanguage = _uiLanguage
            };
            _webHost.WebReady += WebHostReady;
            _webHost.CommandReceived += WebCommandReceived;
            _webHost.HostFailure += WebHostFailure;

            _shellResults = shellResults ?? new TaskpaneShellResultsHost();
            _shellResults.View.Dock = DockStyle.Fill;
            _shellResults.HostReady += ShellResultsReady;
            _shellResults.HostFailure += ShellResultsFailure;
            _shellResults.View.Resize += ShellResultsViewResized;

            _matchLabel = new Label
            {
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                Padding = new Padding(7, 0, 5, 0),
                BackColor = System.Drawing.Color.FromArgb(240, 245, 248),
                ForeColor = System.Drawing.SystemColors.ControlText,
                Text = T("match.none")
            };
            _matchToolTip.SetToolTip(_matchLabel, T("match.none"));

            _statusLabel = new Label
            {
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                Padding = new Padding(7, 0, 5, 0),
                BackColor = System.Drawing.SystemColors.Control,
                ForeColor = System.Drawing.SystemColors.ControlText,
                Text = _status
            };

            TableLayoutPanel layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 4,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            layout.Controls.Add(_webHost, 0, 0);
            layout.Controls.Add(_shellResults.View, 0, 1);
            layout.Controls.Add(_matchLabel, 0, 2);
            layout.Controls.Add(_statusLabel, 0, 3);

            Dock = DockStyle.Fill;
            BackColor = System.Drawing.SystemColors.Window;
            Controls.Add(layout);

            _monitorTimer.Interval = 3000;
            _monitorTimer.Tick += MonitorTimerTick;
            _selectionTimer.Interval = 400;
            _selectionTimer.Tick += SelectionTimerTick;
        }

        internal void BeginConnect()
        {
            SafeOnUi(delegate
            {
                _monitorTimer.Start();
                _selectionTimer.Start();
                BeginNewResultSet();
                ScheduleSearch(true, false);
            });
        }

        internal void ApplyFolderScopePath(string ignoredPath)
        {
            // Folder scope is intentionally unavailable in the taskpane.
            _searchMode = 3;
            _scopeMode = TaskpaneSearchScope.AllMachine;
            _scopePath = String.Empty;
            PublishState(null);
        }

        internal bool WaitForSearchIdle(TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow.Add(timeout);
            if (!_searchCoordinator.WaitForIdle(timeout)) return false;
            Task population;
            lock (_populationGate) population = _populationTask;
            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return population.IsCompleted;
            try { return population.Wait(remaining); }
            catch (AggregateException aggregate)
            {
                return aggregate.Flatten().InnerExceptions.All(delegate(Exception error)
                {
                    return error is OperationCanceledException;
                });
            }
        }

        internal int ActiveSearchRequestCount { get { return _searchCoordinator.ActiveRequestCount; } }
        internal int CurrentScopeForTesting { get { return _scopeMode; } }
        internal int SearchDebounceMillisecondsForTesting { get { return _searchScheduler.DelayMilliseconds; } }
        internal string SearchTextForTesting { get { return _searchText; } }
        internal int SearchModeForTesting { get { return _searchMode; } }
        internal string ScopePathForTesting { get { return _scopePath; } }
        internal long QueryRevisionForTesting { get { return _queryRevision; } }
        internal long ResultSetGenerationForTesting { get { return _resultSetGeneration; } }
        internal long LoadedCountForTesting { get { return _loadedCount; } }
        internal long? TotalResultCountForTesting { get { return _totalResultCount; } }
        internal string StatusForTesting { get { return _status; } }
        internal ITaskpaneShellResultsTarget ShellResultsForTesting { get { return _shellResults; } }
        internal TaskpaneCompositionWebViewHost WebHostForTesting { get { return _webHost; } }
        internal bool ParentDisposeCompletedForTesting
        {
            get { lock (_shutdownGate) return _baseDisposeCompleted; }
        }
        internal bool ShutdownCompletedForTesting
        {
            get { lock (_shutdownGate) return _shutdownCompleted; }
        }
        internal bool ShutdownSucceededForTesting
        {
            get { lock (_shutdownGate) return _shutdownSucceeded; }
        }
        internal bool WebViewShutdownCompletedForTesting
        {
            get { lock (_shutdownGate) return _webViewShutdownCompleted; }
        }

        internal bool ReceiveWebMessageForTesting(string json, out string error)
        {
            TaskpaneWebCommand command;
            if (!TaskpaneWebBridgePolicy.TryParse(json, out command, out error)) return false;
            WebCommandReceived(this, new TaskpaneWebCommandEventArgs(command));
            return true;
        }

        internal void SetSearchTextForTesting(string text)
        {
            ApplySearchShape(text, false);
        }

        internal void SetSearchModeForTesting(int ignoredMode)
        {
            _searchMode = 3;
            _scopeMode = TaskpaneSearchScope.AllMachine;
            _scopePath = String.Empty;
            PublishState(null);
        }

        internal void ApplySearchResultForTesting(
            int generation,
            LiveSearchRequest request,
            BrokerResponse response)
        {
            ApplySearchCompletion(new LiveSearchCompletion(generation, request, response, null));
        }

        internal void ApplyMonitorStateForTesting(BrokerStateDto state) { UpdateState(state, false); }
        internal void ApplyRecoveredMonitorStateForTesting(BrokerStateDto state) { UpdateState(state, true); }
        internal void ApplyMonitorFailureForTesting(Exception error) { ApplyMonitorFailure(error); }

        private void WebHostReady(object sender, EventArgs args)
        {
            PublishState(null);
            BeginNewResultSet();
            ScheduleSearch(true, false);
        }

        private void ShellResultsReady(object sender, EventArgs args)
        {
            ConfigureTaskpaneColumns();
            // The first Broker result may have arrived while ExplorerBrowser was
            // initializing. A new generation safely republishes it from source.
            BeginNewResultSet();
            ScheduleSearch(true, false);
        }

        private void ShellResultsViewResized(object sender, EventArgs args)
        {
            ConfigureTaskpaneColumns();
        }

        /// <summary>
        /// Fits the three Shell columns to the (typically narrow) task pane
        /// instead of leaving the 1220-pixel desktop default, which pushed the
        /// folder column far outside the visible pane.
        /// </summary>
        private void ConfigureTaskpaneColumns()
        {
            TaskpaneShellResultsHost host = _shellResults as TaskpaneShellResultsHost;
            if (host == null || _disposing || !host.IsShellReady) return;
            int available = host.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2;
            if (available <= 0) return;
            ShellResultColumnDefinition[] columns = ShellResultColumnContract.Columns;
            int totalWeight = 0;
            for (int index = 0; index < columns.Length; index++) totalWeight += columns[index].Weight;
            int[] widths = new int[columns.Length];
            int assigned = 0;
            for (int index = 0; index < columns.Length; index++)
            {
                widths[index] = index == columns.Length - 1
                    ? Math.Max(1, available - assigned)
                    : Math.Max(1, available * columns[index].Weight / Math.Max(1, totalWeight));
                assigned += widths[index];
            }
            try { host.ConfigureColumns(widths); }
            catch (Exception exception) { RecordFailure("taskpane-column-layout", exception); }
        }

        private void ResetMatches(IEnumerable<SearchHitDto> hits)
        {
            lock (_matchGate)
            {
                _matchByPath.Clear();
                AddMatchesLocked(hits);
            }
            Interlocked.Increment(ref _matchVersion);
        }

        private void AddMatches(IEnumerable<SearchHitDto> hits)
        {
            lock (_matchGate) AddMatchesLocked(hits);
            Interlocked.Increment(ref _matchVersion);
        }

        private void AddMatchesLocked(IEnumerable<SearchHitDto> hits)
        {
            if (hits == null) return;
            foreach (SearchHitDto hit in hits)
            {
                if (hit == null || String.IsNullOrEmpty(hit.FullPath)) continue;
                if (!_matchByPath.ContainsKey(hit.FullPath)) _matchByPath[hit.FullPath] = hit;
            }
        }

        private void SelectionTimerTick(object sender, EventArgs args)
        {
            try { RefreshMatchLabel(); }
            catch (Exception exception) { RecordFailure("taskpane-match-selection", exception); }
        }

        private void RefreshMatchLabel()
        {
            if (_disposing || IsDisposed || !Visible) return;
            TaskpaneShellResultsHost host = _shellResults as TaskpaneShellResultsHost;
            if (host == null) return;
            int index;
            if (!host.TryGetFocusedIndex(out index)) index = -1;
            long version = Interlocked.Read(ref _matchVersion);
            if (index == _shownFocusedIndex && version == _shownMatchVersion) return;
            _shownFocusedIndex = index;
            _shownMatchVersion = version;

            string text = T("match.none");
            string path;
            if (index >= 0 && host.TryGetFocusedPath(out path) && !String.IsNullOrEmpty(path))
            {
                SearchHitDto hit;
                bool found;
                lock (_matchGate) found = _matchByPath.TryGetValue(path, out hit);
                if (found && hit != null) text = FormatMatch(hit);
            }
            if (!String.Equals(_matchLabel.Text, text, StringComparison.Ordinal))
            {
                _matchLabel.Text = text;
                _matchToolTip.SetToolTip(_matchLabel, text);
            }
        }

        private string FormatMatch(SearchHitDto hit)
        {
            LiveSearchRequest active = _lastAppliedRequest;
            bool hasQuery = !String.IsNullOrWhiteSpace(active != null ? active.Text : _searchText);
            string property = !String.IsNullOrEmpty(hit.MatchedProperty)
                ? hit.MatchedProperty
                : (hasQuery ? T("match.fallback") : T("match.dash"));
            string value = String.IsNullOrEmpty(hit.MatchedValue) ? T("match.dash") : hit.MatchedValue;
            if (!String.IsNullOrEmpty(hit.OriginConfiguration)) value = value + "  [" + hit.OriginConfiguration + "]";
            return String.Format(T("match.label"), property, value);
        }

        private void WebHostFailure(object sender, TaskpaneWebHostFailureEventArgs args)
        {
            RecordFailure(args.Stage, args.Exception);
        }

        private void ShellResultsFailure(object sender, ShellResultsFailureEventArgs args)
        {
            _status = T("status.fileViewUnavailable");
            _statusLabel.Text = _status;
            RecordFailure(args.Stage, args.Exception);
            PublishState(null);
        }

        private void WebCommandReceived(object sender, TaskpaneWebCommandEventArgs args)
        {
            try
            {
                TaskpaneWebCommand command = args.Command;
                if (command == null) return;
                if (command.Type == "ready")
                {
                    PublishState(command.RequestId);
                    return;
                }
                if (command.Type == "search")
                {
                    ApplySearchShape(command.Text, command.Immediate);
                    return;
                }
                if (command.Type == "retry")
                {
                    Interlocked.Exchange(ref _pageResetRefreshCount, 0);
                    BrokerProtocol.RetryConnection();
                    _status = T("status.reconnectingBg");
                    PublishState(command.RequestId);
                    BeginNewResultSet();
                    ScheduleSearch(true, true);
                }
            }
            catch (Exception exception)
            {
                RecordFailure("taskpane-bridge", exception);
                _webHost.PostError(args.Command == null ? null : args.Command.RequestId,
                    T("status.retryAction"));
            }
        }

        private void ApplySearchShape(string text, bool immediate)
        {
            string normalized = text ?? String.Empty;
            bool changed = !String.Equals(_searchText, normalized, StringComparison.Ordinal);
            _searchText = normalized;
            _searchMode = 3;
            _scopeMode = TaskpaneSearchScope.AllMachine;
            _scopePath = String.Empty;
            if (changed)
            {
                Interlocked.Exchange(ref _pageResetRefreshCount, 0);
                BeginNewResultSet();
            }
            ScheduleSearch(immediate, true);
        }

        private void ScheduleSearch(bool immediate, bool isInteractive)
        {
            _searchCoordinator.CancelCurrent();
            if (immediate) _searchScheduler.SubmitImmediately(isInteractive);
            else _searchScheduler.InputChanged(isInteractive);
        }

        private void SubmitScheduledSearch(bool isInteractive)
        {
            SafeOnUi(delegate { StartSearch(isInteractive); });
        }

        private void StartSearch(bool isInteractive)
        {
            if (_disposing || IsDisposed || Disposing) return;
            _searchMode = 3;
            _scopeMode = TaskpaneSearchScope.AllMachine;
            _scopePath = String.Empty;

            // A SOLIDWORKS session can change Design Library locations after
            // the taskpane was created. Refresh once for this new logical
            // result set, then freeze the returned roots in LiveSearchRequest
            // so all subsequent pages retain one consistent boundary.
            DateTime nowUtc = DateTime.UtcNow;
            if (!_librarySettingsInjected &&
                nowUtc - _librarySettingsLoadedAtUtc >= LibrarySettingsRefreshInterval)
            {
                _librarySettings = TaskpaneLibrarySettings.Load(_swApplication);
                _librarySettingsLoadedAtUtc = nowUtc;
            }

            LiveSearchRequest request;
            string error;
            if (!_requestFactory.TryCreate(
                (_searchText ?? String.Empty).Trim(),
                3,
                CurrentKinds(),
                TaskpaneSearchScope.AllMachine,
                String.Empty,
                true,
                ActiveLibraryRoots(),
                out request,
                out error))
            {
                BeginNewResultSet();
                _status = String.IsNullOrWhiteSpace(error) ? T("status.libraryNotConfigured") : error;
                PublishState(null);
                return;
            }

            _status = T("status.librarySearching");
            PublishState(null);
            _searchCoordinator.Submit(request.WithPage(0, InitialPageSize, isInteractive));
        }

        private void SearchCompleted(LiveSearchCompletion completion)
        {
            SafeOnUi(delegate { ApplySearchCompletion(completion); });
        }

        private void ApplySearchCompletion(LiveSearchCompletion completion)
        {
            if (_disposing || !_searchCoordinator.IsCurrent(completion.Generation)) return;
            if (completion.Error != null)
            {
                if (completion.Error is BrokerAppExitMarkedException)
                {
                    PublishExplicitAppExitState(null);
                    return;
                }
                _explicitAppExitMarked = false;
                _connectionFailed = true;
                _status = completion.Error is BrokerProtocolMismatchException
                    ? T("prefix.versionMismatch") + completion.Error.Message
                    : T("status.bgUnavailable");
                PublishState(null);
                return;
            }
            BrokerResponse response = completion.Response;
            if (response == null) return;

            string[] roots = completion.Request.LibraryRoots ?? new string[0];
            List<SearchHitDto> hits;
            if (!TryAcceptLibraryPage(response.Hits, roots, out hits))
            {
                BeginNewResultSet();
                _status = roots.Length == 0
                    ? T("status.libraryNotConfigured")
                    : T("status.outsideLibraryRejected");
                PublishState(null);
                return;
            }

            CancellationTokenSource cancellation = RotatePopulation(false, true);
            long generation = _resultSetGeneration;
            LiveSearchRequest accepted = completion.Request.WithPage(0, InitialPageSize)
                .WithPagingSnapshot(response.IndexRevision, response.PageFingerprint);
            _lastAppliedRequest = accepted;
            _explicitAppExitMarked = false;
            _connectionFailed = false;
            _loadedCount = hits.Count;
            _totalResultCount = response.TotalCount.HasValue
                ? Math.Max(0, response.TotalCount.Value)
                : hits.Count;
            _hasMoreResults = response.HasMore == true || _loadedCount < _totalResultCount.Value;
            UpdateState(response.State, false);

            ShellPopulationTicket first = _shellResults.Replace(
                generation,
                hits.Select(delegate(SearchHitDto hit) { return hit.FullPath; }));
            ResetMatches(hits);
            _status = ResultCountStatus();
            PublishState(null);

            Task population = Task.Factory.StartNew(
                delegate { PopulateRemaining(generation, accepted, response, first, cancellation); },
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach,
                TaskScheduler.Default);
            lock (_populationGate) _populationTask = population;
        }

        private void PopulateRemaining(
            long generation,
            LiveSearchRequest accepted,
            BrokerResponse firstResponse,
            ShellPopulationTicket firstTicket,
            CancellationTokenSource cancellation)
        {
            try
            {
                CancellationToken token = cancellation.Token;
                using (firstTicket) firstTicket.Wait(token);
                int offset = firstResponse.Hits == null ? 0 : firstResponse.Hits.Count;
                long? latestTotal = firstResponse.TotalCount;
                bool hasMore = firstResponse.HasMore == true ||
                    (firstResponse.TotalCount.HasValue && offset < firstResponse.TotalCount.Value);
                while (hasMore)
                {
                    token.ThrowIfCancellationRequested();
                    if (generation != Interlocked.Read(ref _resultSetGeneration)) return;

                    LiveSearchRequest pageRequest = accepted.WithPage(offset, PopulationPageSize, false);
                    BrokerResponse page = _search(pageRequest, token);
                    if (page == null || page.PageReset ||
                        page.IndexRevision != accepted.ExpectedRevision ||
                        !String.Equals(page.PageFingerprint, accepted.PageFingerprint, StringComparison.Ordinal))
                    {
                        RequestResultSetRefresh(generation);
                        return;
                    }
                    List<SearchHitDto> hits;
                    if (!TryAcceptLibraryPage(page.Hits, accepted.LibraryRoots, out hits))
                    {
                        ReportPopulationFailure(generation,
                            new InvalidDataException("Broker returned a result outside the Design Library roots."));
                        return;
                    }
                    if (hits.Count == 0)
                    {
                        hasMore = false;
                        break;
                    }

                    using (ShellPopulationTicket ticket = _shellResults.Append(
                        generation,
                        hits.Select(delegate(SearchHitDto hit) { return hit.FullPath; })))
                    {
                        ticket.Wait(token);
                        if (!ticket.Applied) return;
                    }
                    if (generation == Interlocked.Read(ref _resultSetGeneration)) AddMatches(hits);
                    offset += hits.Count;
                    if (page.TotalCount.HasValue) latestTotal = page.TotalCount;
                    hasMore = page.HasMore == true ||
                        (page.TotalCount.HasValue && offset < page.TotalCount.Value);
                    ReportPopulationProgress(generation, offset, latestTotal, hasMore);
                }
                Interlocked.Exchange(ref _pageResetRefreshCount, 0);
                ReportPopulationProgress(generation, offset, latestTotal, false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                ReportPopulationFailure(generation, exception);
            }
            finally
            {
                cancellation.Dispose();
            }
        }

        private void ReportPopulationProgress(long generation, long loaded, long? total, bool hasMore)
        {
            SafeOnUi(delegate
            {
                if (generation != _resultSetGeneration) return;
                _loadedCount = loaded;
                if (total.HasValue) _totalResultCount = Math.Max(0, total.Value);
                _hasMoreResults = hasMore;
                _status = ResultCountStatus();
                PublishState(null);
            });
        }

        private void ReportPopulationFailure(long generation, Exception exception)
        {
            RecordFailure("taskpane-shell-population", exception);
            if (exception is BrokerAppExitMarkedException)
            {
                SafeOnUi(delegate { PublishExplicitAppExitState(null); });
                return;
            }
            SafeOnUi(delegate
            {
                if (generation != _resultSetGeneration) return;
                _explicitAppExitMarked = false;
                _status = T("status.bgUnavailable");
                PublishState(null);
            });
        }

        private void RequestResultSetRefresh(long generation)
        {
            if (Interlocked.Increment(ref _pageResetRefreshCount) > 3)
            {
                return;
            }
            SafeOnUi(delegate
            {
                if (generation != _resultSetGeneration) return;
                BeginNewResultSet();
                ScheduleSearch(false, false);
            });
        }

        private bool TryAcceptLibraryPage(
            IEnumerable<SearchHitDto> source,
            string[] roots,
            out List<SearchHitDto> accepted)
        {
            accepted = new List<SearchHitDto>();
            if (roots == null || roots.Length == 0) return false;
            List<SearchHitDto> input = source == null ? new List<SearchHitDto>() : source.ToList();
            accepted = TaskpaneLibrarySettings.FilterToRoots(input, roots);
            return accepted.Count == input.Count;
        }

        private void BeginNewResultSet()
        {
            unchecked { ++_queryRevision; }
            RotatePopulation(true);
            _lastAppliedRequest = null;
            _loadedCount = 0;
            _totalResultCount = null;
            _hasMoreResults = false;
            ResetMatches(null);
            DisposeTicketWhenComplete(_shellResults.Replace(_resultSetGeneration, new string[0]));
        }

        private CancellationTokenSource RotatePopulation(bool advanceGeneration)
        {
            return RotatePopulation(advanceGeneration, false);
        }

        private CancellationTokenSource RotatePopulation(bool advanceGeneration, bool ownedByWorker)
        {
            CancellationTokenSource previous;
            bool previousOwnedByWorker;
            CancellationTokenSource current = new CancellationTokenSource();
            lock (_populationGate)
            {
                previous = _populationCancellation;
                previousOwnedByWorker = _populationCancellationOwnedByWorker;
                _populationCancellation = current;
                _populationCancellationOwnedByWorker = ownedByWorker;
                if (advanceGeneration) unchecked { ++_resultSetGeneration; }
                _shellResults.CancelBefore(_resultSetGeneration);
            }
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
            if (!previousOwnedByWorker)
            {
                previous.Dispose();
            }
            return current;
        }

        private static void DisposeTicketWhenComplete(ShellPopulationTicket ticket)
        {
            if (ticket == null) return;
            Task.Factory.StartNew(delegate
            {
                try { ticket.Wait(CancellationToken.None); }
                finally { ticket.Dispose(); }
            }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        private async void MonitorTimerTick(object sender, EventArgs args)
        {
            if (_monitorRunning) return;
            _monitorRunning = true;
            try
            {
                BrokerResponse response = await Task.Run(new Func<BrokerResponse>(BrokerProtocol.GetState));
                if (_disposing || IsDisposed || Disposing) return;
                UpdateState(response == null ? null : response.State, true);
            }
            catch (Exception exception)
            {
                if (_disposing || IsDisposed || Disposing) return;
                ApplyMonitorFailure(exception);
            }
            finally
            {
                _monitorRunning = false;
            }
        }

        private void ApplyMonitorFailure(Exception exception)
        {
            if (exception is BrokerAppExitMarkedException)
            {
                PublishExplicitAppExitState(null);
                return;
            }
            _explicitAppExitMarked = false;
            _connectionFailed = true;
            _status = exception is BrokerProtocolMismatchException
                ? T("prefix.versionMismatch") + exception.Message
                : T("status.bgUnavailable");
            PublishState(null);
        }

        private void UpdateState(BrokerStateDto state, bool requeryOnRevisionChange)
        {
            if (state == null) return;
            _lastState = state;
            bool recovered = _connectionFailed;
            _explicitAppExitMarked = false;
            _connectionFailed = false;
            bool changed = _revisionTracker.Observe(state.Epoch, state.Revision, state.Phase);
            // State-only monitor ticks never touch ExplorerBrowser or its result
            // folder. A committed revision schedules one new query generation.
            PublishState(null);
            if (requeryOnRevisionChange && (recovered || changed))
            {
                BeginNewResultSet();
                ScheduleSearch(false, false);
            }
        }

        private void PublishExplicitAppExitState(string requestId)
        {
            bool changed = !_explicitAppExitMarked;
            _explicitAppExitMarked = true;
            _connectionFailed = true;
            _status = T("status.appExited");
            if (changed || !String.IsNullOrEmpty(requestId))
            {
                PublishState(requestId);
            }
        }

        private string ResultCountStatus()
        {
            if (ActiveLibraryRoots().Length == 0) return T("result.libraryNotConfigured");
            long count = _totalResultCount.HasValue ? _totalResultCount.Value : _loadedCount;
            return TaskpaneUserText.F(
                _uiLanguage,
                "result.libraryFileCount",
                count.ToString(CultureInfo.InvariantCulture));
        }

        private void PublishState(string requestId)
        {
            _statusLabel.Text = _status ?? String.Empty;
            try
            {
                _webHost.PostMessage("state", requestId, new
                {
                    query = _searchText,
                    mode = "library",
                    scope = new
                    {
                        folder = false,
                        kind = "library",
                        rootPath = String.Empty,
                        roots = ActiveLibraryRoots(),
                        summary = T("scope.allLibraries")
                    },
                    busy = _searchCoordinator.ActiveRequestCount != 0,
                    canRetry = _connectionFailed && !_explicitAppExitMarked,
                    resultSummary = _totalResultCount.HasValue
                        ? TaskpaneUserText.F(
                            _uiLanguage,
                            "result.countSuffix",
                            _totalResultCount.Value.ToString(CultureInfo.InvariantCulture))
                        : "",
                    rootPath = String.Empty,
                    status = _status,
                    language = _uiLanguage,
                    hasMore = _hasMoreResults,
                    totalResultCount = _totalResultCount.HasValue ? _totalResultCount.Value : _loadedCount,
                    loading = _searchCoordinator.ActiveRequestCount != 0,
                    revision = _lastState == null ? 0 : _lastState.Revision,
                    queryRevision = _queryRevision
                });
            }
            catch (Exception exception)
            {
                RecordFailure("taskpane-post-state", exception);
            }
        }

        private int[] CurrentKinds()
        {
            return (int[])SupportedKinds.Clone();
        }

        private string[] ActiveLibraryRoots() { return _librarySettings.Roots; }

        private void SafeOnUi(Action action)
        {
            if (action == null || _disposing || IsDisposed || Disposing) return;
            if (!InvokeRequired)
            {
                action();
                return;
            }
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        private static void RecordFailure(string stage, Exception exception)
        {
            AddinDiagnostics.WriteFailure(stage, exception);
        }

        internal void BeginShutdown(Action completed)
        {
            bool start = false;
            bool invokeNow = false;
            lock (_shutdownGate)
            {
                if (_shutdownCompleted) invokeNow = completed != null;
                else
                {
                    if (completed != null) _shutdownCallbacks.Add(completed);
                    if (!_shutdownStarted)
                    {
                        _shutdownStarted = true;
                        start = true;
                    }
                }
            }
            if (invokeNow)
            {
                InvokeShutdownCallback(completed);
                return;
            }
            if (!start) return;

            _disposing = true;
            try
            {
                _monitorTimer.Stop();
                _monitorTimer.Tick -= MonitorTimerTick;
                _selectionTimer.Stop();
                _selectionTimer.Tick -= SelectionTimerTick;
                _shellResults.View.Resize -= ShellResultsViewResized;
                _webHost.WebReady -= WebHostReady;
                _webHost.CommandReceived -= WebCommandReceived;
                _webHost.HostFailure -= WebHostFailure;
                _shellResults.HostReady -= ShellResultsReady;
                _shellResults.HostFailure -= ShellResultsFailure;
                _searchCoordinator.Completed -= SearchCompleted;
                _searchScheduler.Dispose();
                _searchCoordinator.CancelCurrent();
                RotatePopulation(true);
            }
            catch (Exception exception)
            {
                RecordFailure("taskpane-shutdown-managed", exception);
            }

            // The parent HWND remains alive until the Shell worker has released
            // its cross-apartment IResultsFolder proxy and the host has completed
            // Unadvise -> Unsite -> Destroy -> COM release on this UI STA. The
            // same parent also remains alive while a WebView2 controller create
            // is in flight; its local lease must close before parent completion.
            try { _webHost.BeginShutdown(WebViewShutdownCompleted); }
            catch (Exception exception)
            {
                RecordFailure("taskpane-webview-shutdown-start", exception);
                _shutdownAttemptEvent.Set();
            }
            try { _shellResults.BeginShutdown(ShellShutdownAttemptCompleted); }
            catch (Exception exception)
            {
                RecordFailure("taskpane-shell-shutdown-start", exception);
                _shutdownAttemptEvent.Set();
            }
        }

        internal bool ShutdownAndWaitOnUi(int timeoutMilliseconds)
        {
            Stopwatch deadline = Stopwatch.StartNew();
            int boundedTimeout = Math.Max(0, timeoutMilliseconds);
            BeginShutdown(null);
            while (true)
            {
                if (_shutdownCompletedEvent.WaitOne(0)) return ShutdownSucceededForTesting;
                if (deadline.ElapsedMilliseconds >= boundedTimeout) return false;

                // Consume a prior explicit failure before making this bounded
                // owner-STA retry. The deferred worker-exit post is only a wakeup:
                // correctness does not depend on that WinForms message arriving.
                _shutdownAttemptEvent.Reset();
                try { _webHost.BeginShutdown(WebViewShutdownCompleted); }
                catch (Exception exception)
                {
                    RecordFailure("taskpane-webview-shutdown-retry", exception);
                    return false;
                }
                try { _shellResults.BeginShutdown(ShellShutdownAttemptCompleted); }
                catch (Exception exception)
                {
                    RecordFailure("taskpane-shell-shutdown-retry", exception);
                    return false;
                }

                if (_shutdownCompletedEvent.WaitOne(0)) return ShutdownSucceededForTesting;
                if (_shutdownAttemptEvent.WaitOne(0))
                {
                    _shutdownAttemptEvent.Reset();
                    return false;
                }

                int remaining = boundedTimeout - (int)Math.Min(
                    Int32.MaxValue, deadline.ElapsedMilliseconds);
                if (remaining <= 0) return false;
                int dispatchSlice = Math.Min(remaining, ShutdownOwnerRetrySliceMilliseconds);
                int result;
                try
                {
                    WaitHandle[] shutdownWaits =
                        new WaitHandle[] { _shutdownCompletedEvent, _shutdownAttemptEvent };
                    Func<WaitHandle[], int, int> testWait = ShutdownDispatchWaitForTesting;
                    result = testWait == null
                        ? TaskpaneShellResultsHost.WaitWithComDispatch(shutdownWaits, dispatchSlice)
                        : testWait(shutdownWaits, dispatchSlice);
                }
                catch (Exception exception)
                {
                    RecordFailure("taskpane-shutdown-dispatch-wait", exception);
                    return false;
                }
                // Success publishes both events. CoWait may therefore report
                // the attempt index even though the completed terminal is
                // already visible; the monotonic terminal always wins.
                if (_shutdownCompletedEvent.WaitOne(0)) return ShutdownSucceededForTesting;
                if (result == 0) return false;
                if (result == 1)
                {
                    _shutdownAttemptEvent.Reset();
                    return false;
                }
            }
        }

        private void ShellShutdownAttemptCompleted(ShellShutdownResult result)
        {
            if (result == null || !result.Succeeded)
            {
                RecordFailure(
                    result == null || String.IsNullOrEmpty(result.Stage)
                        ? "taskpane-shell-shutdown"
                        : result.Stage,
                    result == null ? new InvalidOperationException("Shell shutdown returned no result.") : result.Exception);
                _shutdownAttemptEvent.Set();
                return;
            }
            lock (_shutdownGate) _shellShutdownCompleted = true;
            TryCompleteParentShutdownOnUi();
        }

        private void WebViewShutdownCompleted()
        {
            lock (_shutdownGate) _webViewShutdownCompleted = true;
            TryCompleteParentShutdownOnUi();
        }

        private void TryCompleteParentShutdownOnUi()
        {
            lock (_shutdownGate)
            {
                if (_shutdownCompleted || !_shellShutdownCompleted ||
                    !_webViewShutdownCompleted || _parentShutdownInProgress)
                    return;
                _parentShutdownInProgress = true;
            }
            CompleteParentShutdownOnUi();
        }

        private void CompleteParentShutdownOnUi()
        {
            bool baseDisposed = false;
            try
            {
                try { _searchCoordinator.Dispose(); }
                catch (Exception exception) { RecordFailure("taskpane-shutdown-search", exception); }
                try { _monitorTimer.Dispose(); }
                catch (Exception exception) { RecordFailure("taskpane-shutdown-timer", exception); }
                try { _selectionTimer.Dispose(); }
                catch (Exception exception) { RecordFailure("taskpane-shutdown-timer", exception); }
                try { _matchToolTip.Dispose(); }
                catch (Exception exception) { RecordFailure("taskpane-shutdown-tooltip", exception); }

                lock (_shutdownGate)
                {
                    if (_shutdownCompleted) return;
                }

                // Calling the base only after the Shell host completion handshake is
                // what keeps the SOLIDWORKS-owned parent HWND valid during teardown.
                base.Dispose(true);
                baseDisposed = true;
            }
            catch (Exception exception)
            {
                RecordFailure("taskpane-shutdown-finalize", exception);
            }
            finally
            {
                // A base Control teardown failure is not a successful terminal:
                // leave the completion event unsignaled so Disconnect returns
                // false at its bounded deadline and a later owner-STA retry can
                // safely attempt the parent release again.
                if (baseDisposed) SignalShutdownTerminal(true);
                else
                {
                    lock (_shutdownGate) _parentShutdownInProgress = false;
                    _shutdownAttemptEvent.Set();
                }
            }
        }

        private void SignalShutdownTerminal(bool succeeded)
        {
            Action[] callbacks;
            lock (_shutdownGate)
            {
                if (_shutdownCompleted) return;
                _baseDisposeCompleted = succeeded;
                _shutdownSucceeded = succeeded;
                _shutdownCompleted = true;
                callbacks = _shutdownCallbacks.ToArray();
                _shutdownCallbacks.Clear();
            }
            _shutdownCompletedEvent.Set();
            _shutdownAttemptEvent.Set();
            foreach (Action callback in callbacks) InvokeShutdownCallback(callback);
        }

        private static void InvokeShutdownCallback(Action callback)
        {
            try { callback(); }
            catch (Exception exception) { RecordFailure("taskpane-shutdown-callback", exception); }
        }

        protected override void Dispose(bool disposing)
        {
            if (!disposing)
            {
                base.Dispose(false);
                return;
            }
            BeginShutdown(null);
        }
    }
}
