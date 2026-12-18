using L = DownloadManager.Core.Localization.Messages;
using Microsoft.JSInterop;
using DownloadManager.Core;
using DownloadManager.App.Components.Shared;

namespace DownloadManager.App.Components.Pages;

public partial class Home
{
    [Microsoft.AspNetCore.Components.Parameter] public Window? BrowserWindow { get; set; }
    private bool BrowserOnly => BrowserWindow != null;
    [Microsoft.AspNetCore.Components.Parameter] public BrowserDownload? IncomingRequest { get; set; }
    [Microsoft.AspNetCore.Components.Parameter] public Action? CloseBrowserWindow { get; set; }
    private static readonly (string Key, string Label, string Icon)[] Filters =
    [
        ("all", "AllDownloads", "grid"), ("active", "Downloading", "download"),
        ("scheduled", "Scheduled", "clock"), ("paused", "Paused", "pause"), ("completed", "Completed", "check"), ("failed", "Errors", "alert")
    ];
    private static readonly (string Key, string Label)[] FileKinds = [("all", "All"), ("box", "Compressed"), ("document", "Documents"), ("music", "Music"), ("program", "Programs"), ("video", "Video"), ("image", "Images"), ("other", "Other")];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Queue<double> _speedHistory = new(Enumerable.Repeat(0d, 40));
    private Task? _refreshTask;
    private IReadOnlyList<DownloadSnapshot> Downloads = [];
    private string _filter = "all", _kind = "all", _search = "";
    private string Filter { get => _filter; set { if (_filter != value) { _filter = value; _page = 1; RequestPage(); } } }
    private string Kind { get => _kind; set { if (_kind != value) { _kind = value; _page = 1; RequestPage(); } } }
    private string Search { get => _search; set { if (_search != value) { _search = value; _page = 1; RequestPage(); } } }
    private int _page = 1, _pageSize = 20, PageTotal;
    private int Page { get => _page; set { if (_page != value) { _page = value; RequestPage(); } } }
    private int PageSize { get => _pageSize; set { if (_pageSize != value) { _pageSize = value; _page = 1; RequestPage(); } } }
    private bool PageLoading = true;
    private long _pageVersion;
    private long _cachedEngineVersion = -1, _renderedEngineVersion = -1;
    private string? _cachedFilter, _cachedKind, _cachedSearch;
    private int _cachedPage, _cachedPageSize;
    private IReadOnlyList<Guid> _cachedPageIds = [];
    private bool _chartSettled = true;
    private IReadOnlyList<DownloadSnapshot> VisibleDownloads = [];
    private int TotalPages => PageSize == 0 ? 1 : Math.Max(1, (int)Math.Ceiling((double)PageTotal / PageSize));
    private bool Ready, ShowAdd, ShowSettings, ShowBatch, Busy, Minimal, SettingsScheduledSequential = true, ShowScheduler;
    private bool SettingsAutoCheckUpdates = true, SettingsAutoDownloadUpdates;
    private string SettingsAutoUpdateCheckTime = AppUpdater.DefaultCheckTime;
    private AppUpdateInfo? UpdateModalInfo;
    private string NewUrl = "", NewFileName = "", NewDirectory = "", SettingsDirectory = "", SettingsTempDirectory = "";
    private long? NewFileSize;
    private bool FileSizeLoading;
    private MediaDetails? NewMediaDetails;
    private string? NewReferrer;
    private string? _mediaLookupError;
    private string NewMediaChoice = "best";
    private string AddTab = "details";
    private ScheduleChoice Plan = new();
    private void CreateQueue() => ShowScheduler = true;
    private void SchedulerClosed(Guid? id)
    {
        ShowScheduler = false;
        if (id != null) { Plan.Enabled = Plan.Named = true; Plan.QueueId = id; }
        Refresh();
    }
    private string BatchText = "", SourceTab = "text", BatchTab = "text";
    private List<BatchLink> BatchLinks = [];
    private DownloadProxyEditor? _singleProxyEditor, _batchProxyEditor;
    private IReadOnlyList<NetworkAdapterInfo> AvailableAdapters = [];
    private IReadOnlyList<string> NewNetworkInterfaces = [];
    private IReadOnlyList<string> BatchNetworkInterfaces = [];
    private bool? NewSupportsRanges;
    private CancellationTokenSource? _nameLookup;
    private bool _nameEdited;
    private int _settingsConnections = DownloadSettings.RecommendedConnections();
    private int SettingsConnections { get => _settingsConnections; set => _settingsConnections = Math.Clamp(value, DownloadSettings.MinConnectionsPerDownload, DownloadSettings.MaxConnectionsPerDownload); }
    private int _settingsSimultaneous = DownloadSettings.DefaultSimultaneousDownloads;
    private int SettingsSimultaneous { get => _settingsSimultaneous; set => _settingsSimultaneous = Math.Clamp(value, DownloadSettings.MinSimultaneousDownloads, DownloadSettings.MaxSimultaneousDownloads); }
    private int _settingsRetryCount = DownloadSettings.DefaultDownloadRetryCount;
    private int SettingsRetryCount { get => _settingsRetryCount; set => _settingsRetryCount = Math.Clamp(value, DownloadSettings.MinDownloadRetryCount, DownloadSettings.MaxDownloadRetryCount); }
    private ProxyMode SettingsProxyMode = ProxyMode.Direct;
    private ProxyProtocol SettingsProxyProtocol = ProxyProtocol.Http;
    private string SettingsProxyHost = "", SettingsProxyUsername = "", SettingsProxyPassword = "";
    private string SettingsLanguage = "en";
    private AppThemeMode SettingsTheme = AppThemeMode.System;
    private string SettingsBrowserFileTypes = "";
    private string SettingsTab = "general";
    private int SettingsProxyPort = 8080;
    private string? FormError, _toast;
    private int _toastVersion;
    private string? Toast
    {
        get => _toast;
        set
        {
            _toast = value;
            var version = ++_toastVersion;
            if (value != null) _ = DismissToastLaterAsync(version, _lifetime.Token);
        }
    }
    private async Task DismissToastLaterAsync(int version, CancellationToken cancellation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), cancellation);
            await InvokeAsync(() =>
            {
                if (!cancellation.IsCancellationRequested && version == _toastVersion)
                {
                    Toast = null;
                    StateHasChanged();
                }
            });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }
    private DownloadSnapshot? RemoveTarget;
    private bool RemoveDeleteFile, ShowClearHistory;
    private DownloadSnapshot? EditScheduleTarget;
    private BrowserDownload? BrowserRequest;
    private bool BrowserHostReady => BrowserHostRegistration.Registered;

    private double TotalSpeed => Downloads.Sum(d => d.BytesPerSecond);
    private int ActiveConnections => Downloads.Where(d => d.Status == DownloadStatus.Downloading).Sum(d => Math.Min(d.RequestedConnections, d.Segments.Count(s => s.End == null || s.DownloadedBytes < s.End - s.Start + 1)));
    private string ChartPoints
    {
        get
        {
            var max = Math.Max(1024, _speedHistory.Max());
            return string.Join(" ", _speedHistory.Select((s, i) => FormattableString.Invariant($"{i * 160d / 39:0.0},{38 - s / max * 34:0.0}")));
        }
    }

    protected override async Task OnInitializedAsync()
    {
        try
        {
            await Engine.InitializeAsync();
            ApplyLanguage(Engine.Settings.Language);
            Desktop.EffectiveThemeChanged += OnEffectiveThemeChanged;
            Desktop.ApplyTheme(Engine.Settings.Theme);
            if (!BrowserOnly)
            {
                Updater.UpdateAvailable += OnUpdateAvailable;
                Updater.UpdateDownloadStarted += OnUpdateDownloadStarted;
                Updater.StateChanged += OnUpdaterStateChanged;
                if (Updater.PendingModalUpdate is { } pendingUpdate)
                    UpdateModalInfo = pendingUpdate;
            }
            Ready = true;
            if (BrowserOnly && IncomingRequest is { Links: { Length: > 0 } links } batch)
            {
                OpenBatch();
                BrowserRequest = batch;
                BatchLinks = links.Select(url => new BatchLink(url, true)).ToList();
                _ = LoadBatchSizesAsync(BatchLinks);
            }
            else if (BrowserOnly && IncomingRequest is { } incoming)
            {
                OpenAdd(); BrowserRequest = incoming; NewUrl = incoming.Url; NewFileName = incoming.FileName ?? ""; NewReferrer = incoming.Referrer;
                _nameEdited = !string.IsNullOrWhiteSpace(NewFileName);
                if (incoming.MediaDetails != null || incoming.MediaChoice != null)
                {
                    NewMediaDetails = incoming.MediaDetails;
                    NewMediaChoice = incoming.MediaChoice ?? incoming.MediaDetails?.Choices.FirstOrDefault()?.Id ?? "best";
                    MediaChoiceChanged();
                    if (NewMediaDetails == null && YouTubeMedia.IsYouTube(NewUrl))
                        _ = SuggestNameAsync(NewUrl);
                }
                else
                {
                    _ = SuggestNameAsync(NewUrl);
                }
            }
            Refresh();
            await RefreshPageAsync();
            _refreshTask = RefreshLoopAsync();
        }
        catch (Exception ex) { PageLoading = false; Toast = L.Get("EngineInitFailed") + ex.Message; }
    }

    private async Task RefreshLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token))
            {
                await InvokeAsync(async () =>
                {
                    var currentVersion = Engine.StateVersion;
                    if (!Downloads.Any(d => d.IsActive) && currentVersion == _renderedEngineVersion && _chartSettled && BrowserRequest == null)
                        return;
                    Refresh();
                    await RefreshPageAsync();
                    _renderedEngineVersion = Engine.StateVersion;
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }
    private async Task RefreshPageAsync()
    {
        var version = _pageVersion;
        var engineVersion = Engine.StateVersion;
        var filter = Filter; var kind = Kind; var search = Search; var page = Page; var size = PageSize;
        if (engineVersion == _cachedEngineVersion && filter == _cachedFilter && kind == _cachedKind &&
            search == _cachedSearch && page == _cachedPage && size == _cachedPageSize)
        {
            var byId = Downloads.ToDictionary(d => d.Id);
            VisibleDownloads = _cachedPageIds.Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
            PageLoading = false;
            return;
        }
        var result = await Engine.GetPageIdsAsync(filter, kind, search, page, size);
        if (version != _pageVersion || filter != Filter || kind != Kind || search != Search || page != Page || size != PageSize) return;
        PageTotal = result.Total;
        if (Page > TotalPages) { Page = TotalPages; return; }
        _cachedEngineVersion = engineVersion;
        _cachedFilter = filter;
        _cachedKind = kind;
        _cachedSearch = search;
        _cachedPage = page;
        _cachedPageSize = size;
        _cachedPageIds = result.Ids;
        VisibleDownloads = Downloads.Count > 0
            ? MapVisible(_cachedPageIds, Downloads)
            : Engine.GetSnapshotsByIds(_cachedPageIds);
        PageLoading = false;
    }
    private static IReadOnlyList<DownloadSnapshot> MapVisible(IReadOnlyList<Guid> ids, IReadOnlyList<DownloadSnapshot> snapshots)
    {
        if (ids.Count == 0) return [];
        var byId = snapshots.ToDictionary(d => d.Id);
        var list = new List<DownloadSnapshot>(ids.Count);
        foreach (var id in ids)
            if (byId.TryGetValue(id, out var item))
                list.Add(item);
        return list;
    }
    private void RequestPage()
    {
        _pageVersion++;
        PageLoading = true;
        if (Ready) _ = LoadRequestedPageAsync();
    }
    private async Task LoadRequestedPageAsync()
    {
        var version = _pageVersion;
        try { await InvokeAsync(StateHasChanged); await Task.Yield(); await RefreshPageAsync(); }
        catch (Exception ex) { if (version == _pageVersion) { PageLoading = false; Toast = ex.Message; } }
        finally { if (!_lifetime.IsCancellationRequested) await InvokeAsync(StateHasChanged); }
    }
    private void Refresh()
    {
        Downloads = Engine.GetDownloads();
        if (BrowserRequest?.IsExpired == true && !Busy)
        {
            BrowserRequest = null; ShowAdd = false;
            if (BrowserOnly) { CloseBrowserWindow?.Invoke(); return; }
            Toast = L.Get("BrowserTimeoutContinued");
        }
        _speedHistory.Enqueue(TotalSpeed);
        if (_speedHistory.Count > 40) _speedHistory.Dequeue();
        _chartSettled = TotalSpeed == 0 && _speedHistory.All(s => s == 0);
    }
    private async Task ChangeMinimalAsync(bool minimal)
    {
        try { await Desktop.SetMinimalAsync(minimal); Minimal = minimal; }
        catch (Exception ex) { Toast = ex.Message; }
    }
    private async Task RestoreForBrowserAsync()
    {
        await ChangeMinimalAsync(false);
        await InvokeAsync(StateHasChanged);
    }
    private static bool MatchesFilter(DownloadSnapshot d, string filter) => filter switch
    {
        "active" => d.IsActive || d.Status == DownloadStatus.Queued,
        "scheduled" => d.Status == DownloadStatus.Scheduled,
        "paused" => d.Status == DownloadStatus.Paused,
        "completed" => d.Status == DownloadStatus.Completed,
        "failed" => d.Status == DownloadStatus.Failed, _ => true
    };
    private int Count(string filter) => Downloads.Count(d => MatchesFilter(d, filter));

    private void OpenAdd()
    {
        NewUrl = ""; NewFileName = ""; NewFileSize = null; FileSizeLoading = false; FormError = null; Plan = new(); AddTab = "details";
        _nameLookup?.Cancel(); _nameEdited = false;
        _singleProxyEditor = null;
        NewMediaDetails = null; NewMediaChoice = "best"; NewReferrer = null;
        NewSupportsRanges = null; NewNetworkInterfaces = [];
        RefreshAdapters();
        var settings = Engine.Settings;
        NewDirectory = settings.DownloadDirectory;
        ShowAdd = true;
    }
    private void OpenSettings()
    {
        var settings = Engine.Settings;
        SettingsDirectory = settings.DownloadDirectory;
        SettingsTempDirectory = settings.TemporaryDirectory;
        SettingsLanguage = settings.Language;
        SettingsTheme = settings.Theme;
        SettingsBrowserFileTypes = settings.BrowserFileTypes;
        SettingsScheduledSequential = settings.ScheduledDownloadsSequential;
        SettingsAutoCheckUpdates = settings.AutoCheckUpdates;
        SettingsAutoUpdateCheckTime = settings.AutoUpdateCheckTime;
        SettingsAutoDownloadUpdates = settings.AutoDownloadUpdates;
        SettingsTab = "general";
        SettingsConnections = settings.ConnectionsPerDownload;
        SettingsSimultaneous = settings.SimultaneousDownloads;
        SettingsRetryCount = settings.DownloadRetryCount;
        SettingsProxyMode = settings.Proxy.Mode;
        SettingsProxyProtocol = settings.Proxy.Protocol;
        SettingsProxyHost = settings.Proxy.Host;
        SettingsProxyPort = settings.Proxy.Port;
        SettingsProxyUsername = settings.Proxy.Username;
        SettingsProxyPassword = settings.Proxy.Password;
        FormError = null;
        ShowSettings = true;
    }
    private void CloseModals()
    {
        if (Busy) return;
        _nameLookup?.Cancel();
        _batchLookup?.Cancel();
        BrowserRequest?.Complete(false);
        BrowserRequest = null;
        ShowAdd = ShowSettings = ShowBatch = false; EditScheduleTarget = null;
        SettingsProxyPassword = "";
        FormError = null;
        if (BrowserOnly) CloseBrowserWindow?.Invoke();
    }
    private async Task Paste()
    {
        try { NewUrl = (await Desktop.ReadClipboardAsync())?.Trim() ?? ""; NewSupportsRanges = null; NewReferrer = null; NewMediaDetails = null; NewMediaChoice = "best"; _nameEdited = false; NormalizeSingleNetworkSelection(); _ = SuggestNameAsync(NewUrl); }
        catch (Exception ex) { FormError = L.Get("ClipboardFailed") + ex.Message; }
    }
    private void UrlChanged(Microsoft.AspNetCore.Components.ChangeEventArgs args)
    {
        NewUrl = args.Value?.ToString() ?? "";
        NewSupportsRanges = null; NewReferrer = null; NewMediaDetails = null; NewMediaChoice = "best"; _nameEdited = false; NewFileName = "";
        NormalizeSingleNetworkSelection();
        _ = SuggestNameAsync(NewUrl);
    }
    private void FileNameChanged(Microsoft.AspNetCore.Components.ChangeEventArgs args)
    {
        NewFileName = args.Value?.ToString() ?? "";
        _nameEdited = true;
    }
    private async Task SuggestNameAsync(string url)
    {
        _nameLookup?.Cancel();
        if (FormError == _mediaLookupError) FormError = null;
        _mediaLookupError = null;
        NewFileSize = null;
        NewMediaDetails = null;
        FileSizeLoading = Uri.TryCreate(url, UriKind.Absolute, out var validUri) && validUri.Scheme is "http" or "https";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var candidate = Uri.UnescapeDataString(uri.Segments.LastOrDefault() ?? "").Trim('/');
            if (!string.IsNullOrWhiteSpace(candidate) && !_nameEdited && string.IsNullOrWhiteSpace(NewFileName)) NewFileName = DownloadEngine.CleanFileName(candidate);
        }
        var lookup = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _nameLookup = lookup;
        try
        {
            await Task.Delay(500, lookup.Token);
            if (YouTubeMedia.IsYouTube(url) || GenericMedia.LooksLikeHlsUrl(url) || GenericMedia.LooksLikeMpdUrl(url) || GenericMedia.LooksLikeInstagramUrl(url))
            {
                NewSupportsRanges = false;
                NormalizeSingleNetworkSelection();
                lookup.CancelAfter(TimeSpan.FromSeconds(60));
                if (YouTubeMedia.IsYouTube(url))
                {
                    var media = await Engine.GetYouTubeDetailsAsync(url, _singleProxyEditor?.GetProxy(), lookup.Token);
                    if (ShowAdd && NewUrl == url && !lookup.IsCancellationRequested)
                    {
                        NewMediaDetails = media;
                        if (!media.Choices.Any(c => c.Id == NewMediaChoice)) NewMediaChoice = "best";
                        NewFileSize = media.Choices.FirstOrDefault(c => c.Id == NewMediaChoice)?.Size;
                        if (!_nameEdited) NewFileName = DownloadEngine.CleanFileName(media.Title) + (NewMediaChoice == "mp3" ? ".mp3" : ".mkv");
                    }
                    return;
                }
                var probed = await Engine.ProbeBrowserMediaAsync(new(url, PageUrl: null, Title: null, Referrer: NewReferrer), lookup.Token, _singleProxyEditor?.GetProxy());
                if (probed.Ok && probed.Choices.Count > 0 && ShowAdd && NewUrl == url && !lookup.IsCancellationRequested)
                {
                    NewMediaDetails = new MediaDetails(probed.Title, probed.Choices);
                    if (!probed.Choices.Any(c => c.Id == NewMediaChoice)) NewMediaChoice = probed.Choices[0].Id;
                    MediaChoiceChanged();
                }
                return;
            }
            var probeIface = NewNetworkInterfaces.FirstOrDefault();
            var details = await Engine.GetRemoteInfoAsync(url, _singleProxyEditor?.GetProxy(), probeIface, lookup.Token, NewReferrer);
            if (ShowAdd && NewUrl == url && !lookup.IsCancellationRequested)
            {
                if (!_nameEdited) NewFileName = details.FileName;
                NewFileSize = details.Size;
                NewSupportsRanges = details.SupportsRanges;
                NormalizeSingleNetworkSelection();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ArgumentException or HttpRequestException or IOException or TimeoutException or InvalidDataException)
        { if ((YouTubeMedia.IsYouTube(url) || GenericMedia.LooksLikeInstagramUrl(url)) && !lookup.IsCancellationRequested && NewUrl == url) FormError = _mediaLookupError = ex.Message; }
        finally { if (_nameLookup == lookup) { _nameLookup = null; FileSizeLoading = false; if (!_lifetime.IsCancellationRequested) await InvokeAsync(StateHasChanged); } lookup.Dispose(); }
    }
    private async Task AddDownload()
    {
        if (Busy) return;
        Busy = true; FormError = null;
        try
        {
            if (BrowserRequest?.IsExpired == true) throw new InvalidOperationException(L.Get("BrowserTimeout"));
            NormalizeSingleNetworkSelection();
            DateTimeOffset? schedule = Plan.Resolve(Engine);
            var targetUrl = NewUrl.Trim();
            var effectiveChoice = (YouTubeMedia.IsYouTube(targetUrl) || NewMediaChoice == "mp3" ||
                NewMediaChoice.StartsWith("hls:", StringComparison.Ordinal) ||
                NewMediaChoice.StartsWith("dash:", StringComparison.Ordinal) ||
                NewMediaChoice.StartsWith("mux:", StringComparison.Ordinal) ||
                GenericMedia.LooksLikeHlsUrl(targetUrl) ||
                GenericMedia.LooksLikeMpdUrl(targetUrl) ||
                GenericMedia.LooksLikeInstagramUrl(targetUrl))
                ? NewMediaChoice
                : null;
            var pairedAudio = effectiveChoice?.StartsWith("mux:", StringComparison.Ordinal) == true
                ? NewMediaDetails?.Choices.FirstOrDefault(c => c.Id == "mp3")?.Url : null;
            var id = await Engine.AddAsync(new(targetUrl, NewFileName, Engine.Settings.ConnectionsPerDownload, NewDirectory, schedule, _singleProxyEditor?.GetProxy(), effectiveChoice, NewNetworkInterfaces, Referrer: NewReferrer, AudioUrl: pairedAudio, ScheduleId: Plan.Assignment));
            if (BrowserRequest != null && !BrowserRequest.Complete(true))
            {
                await Engine.RemoveAsync(id);
                throw new InvalidOperationException(L.Get("BrowserTimeoutContinue"));
            }
            BrowserRequest = null;
            ShowAdd = false; _filter = "all"; _kind = "all"; _search = ""; _page = 1;
            if (BrowserOnly) { CloseBrowserWindow?.Invoke(); return; }
            Refresh();
            await RefreshPageAsync();
        }
        catch (Exception ex) { FormError = ex.Message; }
        finally { Busy = false; }
    }
    private void MediaChoiceChanged()
    {
        var choice = NewMediaDetails?.Choices.FirstOrDefault(c => c.Id == NewMediaChoice);
        if (choice?.Url is { } choiceUrl) NewUrl = choiceUrl;
        NewFileSize = choice?.Size;
        if (!_nameEdited)
        {
            var ext = NewMediaChoice == "mp3"
                ? ".mp3"
                : choice?.FileExtension ?? (YouTubeMedia.IsYouTube(NewUrl) ? ".mkv" : ".mp4");
            if (NewMediaDetails is { Title.Length: > 0 } media)
                NewFileName = DownloadEngine.CleanFileName(media.Title) + ext;
            else if (!string.IsNullOrWhiteSpace(NewFileName))
                NewFileName = DownloadEngine.CleanFileName(Path.GetFileNameWithoutExtension(NewFileName) + ext);
        }
        NewSupportsRanges = UsesSingleRouteMediaPipeline(NewUrl, NewMediaDetails != null ? NewMediaChoice : null) ? false : null;
        NormalizeSingleNetworkSelection();
    }
    private Task DownloadProxyChanged()
    {
        NormalizeSingleNetworkSelection();
        if (YouTubeMedia.IsYouTube(NewUrl)) return SuggestNameAsync(NewUrl);
        if (Uri.TryCreate(NewUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var p = _singleProxyEditor?.GetProxy();
            if (p == null || p.Mode != ProxyMode.Manual || (!string.IsNullOrWhiteSpace(p.Host) && p.Port is >= 1 and <= 65535))
            {
                NewSupportsRanges = null;
                return SuggestNameAsync(NewUrl);
            }
        }
        return Task.CompletedTask;
    }

    private static bool UsesSingleRouteMediaPipeline(string url, string? choice) =>
        !string.IsNullOrWhiteSpace(url) &&
        (YouTubeMedia.IsYouTube(url) || GenericMedia.LooksLikeHlsUrl(url) || GenericMedia.LooksLikeMpdUrl(url) ||
         GenericMedia.LooksLikeInstagramUrl(url) ||
         choice == "mp3" ||
         (choice != null && (choice.StartsWith("hls:", StringComparison.Ordinal) || choice.StartsWith("dash:", StringComparison.Ordinal) || choice.StartsWith("mux:", StringComparison.Ordinal))));

    private (bool Allowed, string? Reason) SingleMultiNetworkState =>
        GetMultiNetworkState(_singleProxyEditor?.GetProxy(), NewUrl, Engine.Settings.ConnectionsPerDownload, NewSupportsRanges, NewMediaDetails != null ? NewMediaChoice : null);

    private (bool Allowed, string? Reason) BatchMultiNetworkState =>
        GetMultiNetworkState(_batchProxyEditor?.GetProxy(), "", Engine.Settings.ConnectionsPerDownload, null, null);

    private (bool Allowed, string? Reason) GetMultiNetworkState(ProxySettings? customProxy, string url, int connections, bool? supportsRanges, string? mediaChoice)
    {
        if (AvailableAdapters.Count < 2)
            return (false, L.Get("NetworkMultiDisabledSingleAdapter"));
        var effectiveProxyMode = customProxy?.Mode ?? Engine.Settings.Proxy.Mode;
        if (effectiveProxyMode != ProxyMode.Direct)
            return (false, L.Get("NetworkMultiDisabledProxy"));
        if (!string.IsNullOrWhiteSpace(url) && YouTubeMedia.IsYouTube(url))
            return (false, L.Get("NetworkMultiDisabledYouTube"));
        if (UsesSingleRouteMediaPipeline(url, mediaChoice))
            return (false, L.Get("NetworkMultiDisabledMedia"));
        if (connections <= 1)
            return (false, L.Get("NetworkMultiDisabledOneConnection"));
        if (supportsRanges == false)
            return (false, L.Get("NetworkMultiDisabledNoRange"));
        return (true, null);
    }

    private void RefreshAdapters()
    {
        AvailableAdapters = Engine.GetAvailableNetworkAdapters();
        NormalizeSingleNetworkSelection();
        NormalizeBatchNetworkSelection();
    }

    private void NormalizeSingleNetworkSelection()
    {
        if (!SingleMultiNetworkState.Allowed && NewNetworkInterfaces.Count > 1)
            NewNetworkInterfaces = [NewNetworkInterfaces[0]];
    }

    private void NormalizeBatchNetworkSelection()
    {
        if (!BatchMultiNetworkState.Allowed && BatchNetworkInterfaces.Count > 1)
            BatchNetworkInterfaces = [BatchNetworkInterfaces[0]];
    }

    private Task NewNetworkInterfacesChanged(IReadOnlyList<string> ids)
    {
        NewNetworkInterfaces = ids;
        if (!YouTubeMedia.IsYouTube(NewUrl) && Uri.TryCreate(NewUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && NewNetworkInterfaces.Count <= 1 && NewFileSize == null)
            return SuggestNameAsync(NewUrl);
        return Task.CompletedTask;
    }

    private void BatchNetworkInterfacesChanged(IReadOnlyList<string> ids) => BatchNetworkInterfaces = ids;

    private CancellationTokenSource? _batchLookup;
    private void BatchProxyChanged()
    {
        NormalizeBatchNetworkSelection();
        if (BatchLinks.Count > 0) _ = LoadBatchSizesAsync(BatchLinks);
    }
    private void OpenScheduleEditor(DownloadSnapshot job)
    {
        if (job.Status is not (DownloadStatus.Scheduled or DownloadStatus.ScheduleCancelled)) return;
        EditScheduleTarget = job;
        Plan = new() { Enabled = true, Named = job.ScheduleId != null, QueueId = job.ScheduleId,
            Local = job.ScheduledAt?.LocalDateTime ?? DateTime.Now.AddHours(1) };
        FormError = null;
    }
    private async Task SaveSchedule()
    {
        if (Busy || EditScheduleTarget is null) return;
        Busy = true; FormError = null;
        try { await Engine.UpdateScheduleAsync(EditScheduleTarget.Id, Plan.Resolve(Engine)!.Value, Plan.Assignment); EditScheduleTarget = null; Refresh(); await RefreshPageAsync(); }
        catch (Exception ex) { FormError = ex.Message; }
        finally { Busy = false; }
    }
    private async Task SaveSettings()
    {
        if (Busy) return;
        Busy = true; FormError = null;
        try
        {
            string fileTypes;
            try { fileTypes = BrowserFileTypes.Normalize(SettingsBrowserFileTypes); }
            catch (ArgumentException) { SettingsTab = "types"; throw; }
            if (SettingsProxyMode == ProxyMode.Manual)
            {
                try { new ProxySettings { Mode = SettingsProxyMode, Protocol = SettingsProxyProtocol, Host = SettingsProxyHost, Port = SettingsProxyPort, Username = SettingsProxyUsername, Password = SettingsProxyPassword }.Validate(); }
                catch (ArgumentException) { SettingsTab = "proxy"; throw; }
            }
            if (!AppUpdater.TryNormalizeCheckTime(SettingsAutoUpdateCheckTime, out var normalizedUpdateTime))
            {
                SettingsTab = "updates";
                throw new ArgumentException(L.Get("InvalidUpdateCheckTime"));
            }
            await Engine.UpdateSettingsAsync(new()
            {
                DownloadDirectory = SettingsDirectory.Trim(), TemporaryDirectory = SettingsTempDirectory.Trim(), ConnectionsPerDownload = SettingsConnections,
                SimultaneousDownloads = SettingsSimultaneous, Language = SettingsLanguage, Theme = SettingsTheme, BrowserFileTypes = fileTypes,
                DownloadRetryCount = SettingsRetryCount,
                ScheduledDownloadsSequential = SettingsScheduledSequential,
                AutoCheckUpdates = SettingsAutoCheckUpdates,
                AutoUpdateCheckTime = normalizedUpdateTime,
                AutoDownloadUpdates = SettingsAutoDownloadUpdates,
                Proxy = new()
                {
                    Mode = SettingsProxyMode, Protocol = SettingsProxyProtocol,
                    Host = SettingsProxyHost, Port = SettingsProxyPort,
                    Username = SettingsProxyUsername, Password = SettingsProxyPassword
                }
            });
            ApplyLanguage(SettingsLanguage);
            Desktop.ApplyTheme(SettingsTheme);
            Updater.NotifyScheduleChanged();
            ShowSettings = false; Toast = Text["SettingsSaved"];
            SettingsProxyPassword = "";
        }
        catch (Exception ex) { FormError = ex.Message; }
        finally { Busy = false; }
    }
    private static void ApplyLanguage(string language)
    {
        L.SetLanguage(language);
        var culture = System.Globalization.CultureInfo.GetCultureInfo(language == "en" ? "en" : "fa");
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
        System.Globalization.CultureInfo.CurrentCulture = culture;
        System.Globalization.CultureInfo.CurrentUICulture = culture;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            foreach (var window in Application.Current?.Windows ?? []) window.Title = L.Get("AppTitle");
        });
    }

    private string? _documentLanguage, _documentTheme;
    private DotNetObjectReference<Home>? _clipboardReference;
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            _clipboardReference = DotNetObjectReference.Create(this);
            await JS.InvokeVoidAsync("fluxLocalization.registerPasteShortcut", _clipboardReference);
        }
        var language = L.Culture.Name;
        if (_documentLanguage != language)
        {
            await JS.InvokeVoidAsync("fluxLocalization.apply", language, L.Get("AppTitle"), L.Get("UiError"), L.Get("Reload"), L.Get("Dismiss"));
            _documentLanguage = language;
        }
        var theme = Desktop.EffectiveTheme;
        if (_documentTheme != theme)
        {
            await JS.InvokeVoidAsync("fluxTheme.apply", theme);
            _documentTheme = theme;
        }
    }

    private void OnEffectiveThemeChanged(string theme) => _ = InvokeAsync(async () =>
    {
        if (_lifetime.IsCancellationRequested) return;
        _documentTheme = theme;
        try { await JS.InvokeVoidAsync("fluxTheme.apply", theme); } catch (JSDisconnectedException) { }
    });
    [JSInvokable]
    public async Task PasteDownloadShortcutAsync(string? clipboardText = null)
    {
        if (!Ready || Busy || ShowScheduler || ShowAdd || ShowSettings || ShowBatch || ShowClearHistory || RemoveTarget != null || EditScheduleTarget != null) return;
        try
        {
            var url = (clipboardText ?? await Desktop.ReadClipboardAsync())?.Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo)) return;
            if (Minimal) await ChangeMinimalAsync(false);
            OpenAdd(); NewUrl = url; _ = SuggestNameAsync(url);
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex) { Toast = L.Get("ClipboardFailed") + ex.Message; }
    }
    private async Task ChooseFolder()
    {
        try { if (await Desktop.PickFolderAsync() is { } path) SettingsDirectory = path; }
        catch (Exception ex) { FormError = ex.Message; }
    }
    private async Task ChooseTempFolder()
    {
        try { if (await Desktop.PickFolderAsync() is { } path) SettingsTempDirectory = path; }
        catch (Exception ex) { FormError = ex.Message; }
    }
    private async Task ChooseDownloadFolder()
    {
        try { if (await Desktop.PickFolderAsync(BrowserWindow) is { } path) NewDirectory = path; }
        catch (Exception ex) { FormError = ex.Message; }
    }
    private void OpenBatch()
    {
        _batchLookup?.Cancel();
        _batchProxyEditor = null;
        BatchNetworkInterfaces = [];
        RefreshAdapters();
        BatchText = ""; BatchLinks = []; Plan = new(); SourceTab = BatchTab = "text"; FormError = null; ShowBatch = true;
    }
    private void ParseBatchText()
    {
        BatchLinks = BatchUrls.Extract(BatchText).Select(url => new BatchLink(url, true)).ToList();
        _ = LoadBatchSizesAsync(BatchLinks);
        if (BatchLinks.Count == 0) FormError = L.Get("NoValidLinks"); else FormError = null;
    }
    private async Task ImportBatchTextAsync()
    {
        try { var text = await Desktop.PickTextFileAsync(); if (text != null) { BatchText = text; ParseBatchText(); } }
        catch (Exception ex) { FormError = ex.Message; }
    }
    private async Task DiscoverBatchAsync()
    {
        try
        {
            var targetUrl = BatchText.Trim();
            var source = await Engine.FetchPageTextAsync(targetUrl, _batchProxyEditor?.GetProxy(), _lifetime.Token);
            var baseUri = new Uri(targetUrl);
            var found = System.Text.RegularExpressions.Regex.Matches(source, "(?:href|src)\\s*=\\s*[\"'](?<u>[^\"'#]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                .Select(m => Uri.TryCreate(baseUri, m.Groups["u"].Value, out var u) ? u.AbsoluteUri : null).Where(u => u != null)!;
            BatchLinks = BatchUrls.Extract(string.Join('\n', found)).Select(url => new BatchLink(url, true)).ToList();
            _ = LoadBatchSizesAsync(BatchLinks);
            if (BatchLinks.Count == 0) FormError = L.Get("NoValidLinks"); else FormError = null;
        }
        catch (Exception ex) { FormError = ex.Message; }
    }
    private async Task AddBatchAsync()
    {
        if (Busy) return; Busy = true; FormError = null;
        try
        {
            NormalizeBatchNetworkSelection();
            var due = Plan.Resolve(Engine);
            var proxy = _batchProxyEditor?.GetProxy();
            proxy?.Validate();
            var links = BatchLinks.Where(x => x.Selected).ToArray();
            foreach (var item in links)
            {
                await Engine.AddAsync(new(item.Url, ScheduledAt: due, Proxy: proxy, NetworkInterfaces: BatchNetworkInterfaces,
                    ScheduleId: Plan.Assignment, Referrer: BrowserRequest?.Referrer));
                item.Selected = false;
            }
            _batchLookup?.Cancel();
            BrowserRequest?.Complete(true);
            BrowserRequest = null;
            ShowBatch = false;
            if (BrowserOnly) { CloseBrowserWindow?.Invoke(); return; }
            Refresh();
            await RefreshPageAsync();
        }
        catch (Exception ex) { FormError = ex.Message; }
        finally { Busy = false; }
    }
    private async Task LoadBatchSizesAsync(List<BatchLink> items)
    {
        _batchLookup?.Cancel();
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _batchLookup = lookup;
        var proxy = _batchProxyEditor?.GetProxy();
        using var limit = new SemaphoreSlim(4);
        await Task.WhenAll(items.Select(async item =>
        {
            try
            {
                item.SizeLoading = true;
                item.Size = null;
                await limit.WaitAsync(lookup.Token);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(12));
                    if (YouTubeMedia.IsYouTube(item.Url)) return;
                    var info = await Engine.GetRemoteInfoAsync(item.Url, proxy, BatchNetworkInterfaces.FirstOrDefault(),
                        timeout.Token, BrowserRequest?.Referrer);
                    if (!lookup.IsCancellationRequested)
                    {
                        item.Size = info.Size;
                        if (info.Format != null) item.Format = info.Format;
                    }
                }
                finally { limit.Release(); }
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or ArgumentException or InvalidDataException or TimeoutException) { }
            finally
            {
                if (!lookup.IsCancellationRequested) { item.SizeLoading = false; await InvokeAsync(StateHasChanged); }
            }
        }));
        if (_batchLookup == lookup) _batchLookup = null;
    }
    private sealed class BatchLink(string url, bool selected)
    {
        public string Url { get; } = url;
        public bool Selected { get; set; } = selected;
        public long? Size { get; set; }
        public bool SizeLoading { get; set; } = true;
        public string Format { get; set; } = Path.GetExtension(new Uri(url).AbsolutePath).TrimStart('.') is { Length: > 0 and <= 12 } ext
            ? ext.ToUpperInvariant() : "—";
    }

    private void SelectLinks(bool selected)
    {
        foreach (var link in BatchLinks) link.Selected = selected;
    }
    private void OpenBrowserExtension()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "BrowserExtension");
        if (!File.Exists(Path.Combine(folder, "manifest.json"))) { FormError = L.Get("ExtensionMissing"); return; }
        RunAction(() => Desktop.OpenFolder(folder));
    }
    private Task Pause(Guid id) => RunActionAsync(() => Engine.PauseAsync(id));
    private Task Resume(Guid id) => RunActionAsync(() => Engine.ResumeAsync(id));
    private Task StartNow(Guid id) => RunActionAsync(() => Engine.StartNowAsync(id));
    private Task StartCancelled(Guid id) => RunActionAsync(() => Engine.StartCancelledAsync(id));
    private Task Redownload(DownloadSnapshot job) => RunActionAsync(() => Engine.RedownloadAsync(job.Id));

    private void OnUpdateAvailable(AppUpdateInfo info) => _ = InvokeAsync(() =>
    {
        if (_lifetime.IsCancellationRequested || BrowserOnly) return;
        UpdateModalInfo = info;
        StateHasChanged();
    });

    private void OnUpdateDownloadStarted(Guid downloadId, AppUpdateInfo info) => _ = InvokeAsync(async () =>
    {
        if (_lifetime.IsCancellationRequested || BrowserOnly) return;
        Toast = L.Format("UpdateDownloadQueued", info.TagName);
        Refresh();
        await RefreshPageAsync();
        StateHasChanged();
    });

    private void OnUpdaterStateChanged() => _ = InvokeAsync(() =>
    {
        if (_lifetime.IsCancellationRequested || BrowserOnly) return;
        StateHasChanged();
    });

    private void UpdateCheckTimeChanged(Microsoft.AspNetCore.Components.ChangeEventArgs args)
    {
        var raw = args.Value?.ToString() ?? "";
        SettingsAutoUpdateCheckTime = AppUpdater.TryNormalizeCheckTime(raw, out var norm) ? norm : raw;
    }

    private async Task CheckUpdatesNowAsync()
    {
        if (Busy || Updater.IsChecking) return;
        await Updater.CheckNowAsync(fromScheduler: false, _lifetime.Token);
    }

    private async Task DownloadUpdateAsync(AppUpdateInfo info)
    {
        if (Busy) return;
        Busy = true; FormError = null;
        try
        {
            var id = await Updater.StartUpdateDownloadAsync(info);
            if (id == null)
            {
                Toast = L.Format("UpdateAssetMissing", info.TagName);
                return;
            }
            UpdateModalInfo = null;
            ShowSettings = false;
            _filter = "all"; _kind = "all"; _search = ""; _page = 1;
            Refresh();
            await RefreshPageAsync();
            Toast = L.Format("UpdateDownloadQueued", info.TagName);
        }
        catch (Exception ex) { FormError = ex.Message; Toast = ex.Message; }
        finally { Busy = false; }
    }

    private void DismissUpdateModal()
    {
        UpdateModalInfo = null;
        Updater.DismissPendingModal();
    }

    private void OpenReleaseUrl(string url) => RunAction(() => Desktop.OpenUrl(url));
    private void AskRemove(DownloadSnapshot job) { RemoveTarget = job; RemoveDeleteFile = false; FormError = null; }
    private void CloseRemoveModal() { RemoveTarget = null; RemoveDeleteFile = false; FormError = null; }
    private void AskClearHistory() { if (Downloads.Count > 0) { ShowClearHistory = true; FormError = null; } }
    private void ShowFile(string path) => RunAction(() => Desktop.ShowFile(path));
    private async Task Remove()
    {
        if (Busy || RemoveTarget == null) return;
        Busy = true;
        FormError = null;
        try { await Engine.RemoveAsync(RemoveTarget.Id, RemoveDeleteFile && RemoveTarget.Status == DownloadStatus.Completed); CloseRemoveModal(); Refresh(); await RefreshPageAsync(); }
        catch (Exception ex) { FormError = ex.Message; }
        finally { Busy = false; }
    }
    private async Task ClearHistory()
    {
        if (Busy) return;
        Busy = true;
        FormError = null;
        try { await Engine.ClearHistoryAsync(); ShowClearHistory = false; _page = 1; Refresh(); await RefreshPageAsync(); }
        catch (Exception ex) { FormError = ex.Message; }
        finally { Busy = false; }
    }
    private async Task PauseAll()
    {
        await RunActionAsync(() => Engine.PauseAllAsync());
    }
    private Task CancelAllScheduled() => RunActionAsync(() => Engine.CancelAllScheduledAsync());
    private async Task ResumeAll()
    {
        foreach (var job in Downloads.Where(d => d.Status == DownloadStatus.Paused).ToArray()) await Resume(job.Id);
    }
    private void RunAction(Action action)
    {
        try { action(); }
        catch (Exception ex) { Toast = ex.Message; }
    }
    private async Task RunActionAsync(Func<Task> action)
    {
        try { await action(); Refresh(); await RefreshPageAsync(); }
        catch (Exception ex) { Toast = ex.Message; }
    }
    public async ValueTask DisposeAsync()
    {
        Desktop.EffectiveThemeChanged -= OnEffectiveThemeChanged;
        if (!BrowserOnly)
        {
            Updater.UpdateAvailable -= OnUpdateAvailable;
            Updater.UpdateDownloadStarted -= OnUpdateDownloadStarted;
            Updater.StateChanged -= OnUpdaterStateChanged;
        }
        BrowserRequest?.Complete(false);
        if (_clipboardReference != null)
        {
            try { await JS.InvokeVoidAsync("fluxLocalization.unregisterPasteShortcut"); } catch (JSDisconnectedException) { }
            _clipboardReference.Dispose();
        }
        await _lifetime.CancelAsync();
        if (_refreshTask != null) await _refreshTask;
        _lifetime.Dispose();
    }
}
