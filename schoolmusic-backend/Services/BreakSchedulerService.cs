using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using schoolmusic_backend.Hubs;
using schoolmusic_backend.Models;
using System.Threading.Channels;

namespace schoolmusic_backend.Services;

public interface IBreakSchedulerService
{
    Task<bool> SkipCurrentTrackAsync();
    ScheduledBreakPlan? GetCurrentPlan();
    int? GetActiveBreakId();
    Task ProcessTickAsync(CancellationToken stoppingToken = default);
    void NotifyScheduleChanged();
    void NotifyPlaybackConfigurationChanged();
    void BeginPendingManualPlayback();
    void CancelPendingManualPlayback();
    Task CommitManualPlaybackAsync(bool resumeBreakAfterPlayback = false, CancellationToken cancellationToken = default);
    Task HandlePlaybackStoppedAsync(CancellationToken cancellationToken = default);
}

public sealed class BreakSchedulerService : BackgroundService, IBreakSchedulerService
{
    private sealed record LibVlcQueueTrack(
        int QueueItemId,
        int SongId,
        string SongUrl,
        string Title,
        string Artist);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<QueueHub> _hubContext;
    private readonly ILogger<BreakSchedulerService> _logger;
    private readonly IAudioPlayerService? _audioPlayer;
    private readonly IPresentationModeService? _presentationMode;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<bool> _wakeUpSignal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false
    });
    private readonly object _planLock = new();
    private TimeSpan _nextDelay = TimeSpan.FromSeconds(5);
    private SystemStatusDto? _lastKioskStatus;
    private PlayerStatusDto? _lastPlayerStatus;
    private int? _activeBreakId;
    private ScheduledBreakPlan? _currentPlan;
    private List<SpotifyQueueTrack> _spotifyTracks = [];
    private List<LibVlcQueueTrack> _libVlcTracks = [];
    private bool _isPresentationBreakActive;
    private int _currentLibVlcIndex = -1;
    private int? _currentLibVlcQueueItemId;
    private int _lastPlayingTrackIndex = -1;
    private bool _queueSubmitted;
    private bool _pausePending;
    private bool _localPlaybackActive;
    private bool _resumePending;
    private bool _manualPlaybackOverride;
    private bool _resumeBreakAfterManualPlayback;
    private bool _breakPlaybackHaltedByInterruption;
    private bool _pendingManualStart;
    private int? _activeSpecialEventId;
    private bool _startupReconciled;
    private bool _spotifyRetryBlocked;
    private int _spotifyFailureCount;
    private DateTimeOffset _nextSpotifyAttemptAtUtc = DateTimeOffset.MinValue;

    public TimeSpan NextDelay => _nextDelay;

    public BreakSchedulerService(
        IServiceScopeFactory scopeFactory,
        IHubContext<QueueHub> hubContext,
        ILogger<BreakSchedulerService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _hubContext = hubContext;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public BreakSchedulerService(
        IServiceScopeFactory scopeFactory,
        IAudioPlayerService audioPlayer,
        IHubContext<QueueHub> hubContext,
        ILogger<BreakSchedulerService> logger,
        TimeProvider? timeProvider = null,
        IPresentationModeService? presentationMode = null)
        : this(scopeFactory, hubContext, logger, timeProvider)
    {
        _audioPlayer = audioPlayer;
        _presentationMode = presentationMode;
        if (_audioPlayer != null)
        {
            _audioPlayer.MediaEnded += OnLocalMediaEnded;
        }
    }

    private void OnLocalMediaEnded() => NotifyScheduleChanged();

    public ScheduledBreakPlan? GetCurrentPlan()
    {
        lock (_planLock) return _currentPlan;
    }

    public int? GetActiveBreakId()
    {
        lock (_planLock) return _activeBreakId;
    }

    public Task ProcessTickAsync(CancellationToken stoppingToken = default) => TickAsync(stoppingToken);

    public void NotifyScheduleChanged()
    {
        if (_wakeUpSignal.Writer.TryWrite(true))
            _logger.LogDebug("Scheduler received a schedule change notification.");
    }

    public void NotifyPlaybackConfigurationChanged()
    {
        lock (_planLock)
        {
            _spotifyRetryBlocked = false;
            _spotifyFailureCount = 0;
            _nextSpotifyAttemptAtUtc = DateTimeOffset.MinValue;
            _queueSubmitted = false;
        }
        NotifyScheduleChanged();
        _logger.LogInformation("Spotify playback configuration changed; automatic playback attempts are enabled again.");
    }

    public void BeginPendingManualPlayback()
    {
        lock (_planLock)
        {
            _pendingManualStart = true;
        }
    }

    public void CancelPendingManualPlayback()
    {
        lock (_planLock)
        {
            _pendingManualStart = false;
        }
    }

    public async Task CommitManualPlaybackAsync(bool resumeBreakAfterPlayback = false, CancellationToken cancellationToken = default)
    {
        int? interruptedItemId;
        int? activeBreakId;
        lock (_planLock)
        {
            _pendingManualStart = false;
            _manualPlaybackOverride = true;
            _resumeBreakAfterManualPlayback = resumeBreakAfterPlayback;
            _breakPlaybackHaltedByInterruption = !resumeBreakAfterPlayback && _activeBreakId.HasValue;
            interruptedItemId = _currentLibVlcQueueItemId;
            _currentLibVlcQueueItemId = null;
            activeBreakId = _activeBreakId;
        }

        if (interruptedItemId.HasValue)
        {
            await MarkQueueItemFinishedAndClearStateAsync(
                interruptedItemId.Value,
                QueueItemStatuses.Skipped,
                activeBreakId,
                cancellationToken);
        }

        NotifyScheduleChanged();
    }

    public async Task HandlePlaybackStoppedAsync(CancellationToken cancellationToken = default)
    {
        int? interruptedItemId;
        int? activeBreakId;
        lock (_planLock)
        {
            _pendingManualStart = false;
            _manualPlaybackOverride = false;
            _resumeBreakAfterManualPlayback = false;
            _localPlaybackActive = false;
            _breakPlaybackHaltedByInterruption = _activeBreakId.HasValue && _isPresentationBreakActive;
            interruptedItemId = _currentLibVlcQueueItemId;
            _currentLibVlcQueueItemId = null;
            activeBreakId = _activeBreakId;
        }

        if (interruptedItemId.HasValue)
        {
            await MarkQueueItemFinishedAndClearStateAsync(
                interruptedItemId.Value,
                QueueItemStatuses.Skipped,
                activeBreakId,
                cancellationToken);
        }

        NotifyScheduleChanged();
    }

    public async Task<bool> SkipCurrentTrackAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();

        int? libVlcQueueItemId;
        bool isPresentationBreak;
        lock (_planLock)
        {
            isPresentationBreak = _isPresentationBreakActive;
            libVlcQueueItemId = _currentLibVlcQueueItemId;
        }

        if (isPresentationBreak && libVlcQueueItemId.HasValue)
        {
            var libVlcItem = await db.QueueItems.FindAsync(libVlcQueueItemId.Value);
            if (libVlcItem == null || !QueueItemStatuses.TryTransition(libVlcItem, QueueItemStatuses.Skipped))
                return false;

            await ClearPlaybackStateAsync(db, CancellationToken.None);
            await db.SaveChangesAsync();

            lock (_planLock)
            {
                _currentLibVlcQueueItemId = null;
            }

            if (_audioPlayer != null)
            {
                await _audioPlayer.StopAsync();
            }

            await scope.ServiceProvider.GetRequiredService<IQueueService>().BroadcastQueueAsync(libVlcItem.BreakId);
            NotifyScheduleChanged();
            return true;
        }

        var spotify = scope.ServiceProvider.GetRequiredService<ISpotifyConnectPlaybackService>();
        ScheduledTrackDto? current;
        lock (_planLock)
        {
            current = _currentPlan != null && _lastPlayingTrackIndex >= 0 &&
                _lastPlayingTrackIndex < _spotifyTracks.Count
                ? _currentPlan.Tracks.FirstOrDefault(track => track.QueueItemId == _spotifyTracks[_lastPlayingTrackIndex].QueueItemId)
                : null;
        }

        if (current == null) return false;
        var item = await db.QueueItems.FindAsync(current.QueueItemId);
        if (item == null || !QueueItemStatuses.TryTransition(item, QueueItemStatuses.Skipped))
            return false;
        await db.SaveChangesAsync();

        await spotify.SkipToNextAsync();
        await scope.ServiceProvider.GetRequiredService<IQueueService>().BroadcastQueueAsync(item.BreakId);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Spotify Connect break scheduler started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Break scheduler tick failed.");
            }

            try
            {
                await WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task WaitForNextTickAsync(CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(_nextDelay);

        try
        {
            await _wakeUpSignal.Reader.ReadAsync(timeout.Token);
            while (_wakeUpSignal.Reader.TryRead(out _))
            {
                // Wiele zmian harmonogramu może zostać obsłużonych przez jeden kolejny cykl.
            }
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // Upłynął adaptacyjny czas oczekiwania — wykonujemy kolejny standardowy cykl.
        }
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
        var breakService = scope.ServiceProvider.GetRequiredService<IBreakService>();
        var queueService = scope.ServiceProvider.GetRequiredService<IQueueService>();
        var now = _timeProvider.GetLocalNow().DateTime;
        var today = DateOnly.FromDateTime(now);
        var weekday = (sbyte)now.DayOfWeek;
        if (weekday == 0) weekday = 7;

        if (!_startupReconciled)
        {
            await ReconcileStartupStateAsync(db, queueService, now, cancellationToken);
            _startupReconciled = true;
        }

        var pendingEvent = await db.SpecialEvents
            .Where(item => item.EventStatus == "pending" && item.StartsAt <= now)
            .OrderBy(item => item.StartsAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (pendingEvent != null)
        {
            BeginPendingManualPlayback();
            pendingEvent.EventStatus = "playing";
            await db.SaveChangesAsync(cancellationToken);
            var player = _audioPlayer ?? scope.ServiceProvider.GetRequiredService<IAudioPlayerService>();
            var result = await player.PlayFileOrUrlAsync(
                pendingEvent.FileUrl,
                pendingEvent.Title ?? "School announcement",
                "School announcement");
            if (result.Success)
            {
                await CommitManualPlaybackAsync(resumeBreakAfterPlayback: true, cancellationToken);
                _activeSpecialEventId = pendingEvent.Id;
                _logger.LogInformation("Rozpoczęto wydarzenie specjalne {EventId}.", pendingEvent.Id);
            }
            else
            {
                CancelPendingManualPlayback();
                pendingEvent.EventStatus = "pending";
                await db.SaveChangesAsync(cancellationToken);
            }
        }

        var localPlayer = _audioPlayer ?? scope.ServiceProvider.GetService<IAudioPlayerService>();
        var localStatus = localPlayer?.GetStatus();
        bool localHasMedia = localStatus?.Source is not null and not "None";
        bool presentationEnabled = _presentationMode?.IsEnabled ?? false;
        bool isScheduledLibVlcActive;
        lock (_planLock)
        {
            isScheduledLibVlcActive = _isPresentationBreakActive && _currentLibVlcQueueItemId.HasValue && !_manualPlaybackOverride;
        }

        if (localHasMedia && !isScheduledLibVlcActive)
        {
            if (!presentationEnabled && (!_localPlaybackActive || _pausePending))
                await PauseSpotifyForLocalPlaybackAsync(scope.ServiceProvider, cancellationToken);
            _localPlaybackActive = true;
            if (localStatus != null)
                await BroadcastPlayerStatusAsync(localStatus, cancellationToken);
            await BroadcastSchoolStatusIfChangedAsync(scope, cancellationToken);
            _nextDelay = TimeSpan.FromSeconds(5);
            return;
        }

        bool manualOverrideActive;
        lock (_planLock)
        {
            manualOverrideActive = _manualPlaybackOverride;
        }

        var localPlaybackJustEnded = (_localPlaybackActive || manualOverrideActive) && !isScheduledLibVlcActive;
        if (localPlaybackJustEnded)
        {
            _localPlaybackActive = false;
            _pausePending = false;
            bool shouldResumeSpotify = !presentationEnabled;
            lock (_planLock)
            {
                var manualWasActive = _manualPlaybackOverride;
                var resumeAfterManual = _resumeBreakAfterManualPlayback;
                _manualPlaybackOverride = false;
                _resumeBreakAfterManualPlayback = false;
                if (manualWasActive && !resumeAfterManual && _activeBreakId.HasValue)
                {
                    _breakPlaybackHaltedByInterruption = true;
                }
                if (_isPresentationBreakActive)
                {
                    shouldResumeSpotify = false;
                }
            }

            if (_activeSpecialEventId is int eventId)
            {
                var completedEvent = await db.SpecialEvents.FindAsync([eventId], cancellationToken);
                if (completedEvent != null)
                {
                    completedEvent.EventStatus = "done";
                    await db.SaveChangesAsync(cancellationToken);
                    _logger.LogInformation("Zakończono wydarzenie specjalne {EventId}.", eventId);
                }
                _activeSpecialEventId = null;
            }

            if (localStatus != null)
                await BroadcastPlayerStatusAsync(localStatus, cancellationToken);

            var spotifyService = shouldResumeSpotify
                ? scope.ServiceProvider.GetService<ISpotifyConnectPlaybackService>()
                : null;
            if (spotifyService != null && CanAttemptSpotify())
            {
                try
                {
                    await spotifyService.ResumeAsync(cancellationToken);
                    _resumePending = false;
                    ResetSpotifyFailures();
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                    ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException or TaskCanceledException)
                {
                    _logger.LogWarning(ex, "Could not resume Spotify after local playback; resume will be retried.");
                    _resumePending = true;
                    RegisterSpotifyFailure(ex);
                }
            }
        }

        if (_resumePending && !_localPlaybackActive && !localPlaybackJustEnded)
        {
            var spotifyService = scope.ServiceProvider.GetService<ISpotifyConnectPlaybackService>();
            if (spotifyService != null && CanAttemptSpotify())
            {
                try
                {
                    await spotifyService.ResumeAsync(cancellationToken);
                    _resumePending = false;
                    ResetSpotifyFailures();
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                    ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException or TaskCanceledException)
                {
                    _logger.LogWarning(ex, "Spotify resume remains pending after local playback.");
                    RegisterSpotifyFailure(ex);
                }
            }
        }

        if (_pausePending && CanAttemptSpotify())
        {
            var pendingPauseService = scope.ServiceProvider.GetService<ISpotifyConnectPlaybackService>();
            if (pendingPauseService != null)
                await RetryPauseAsync(pendingPauseService, cancellationToken);
        }

        var isDayOff = await db.ExceptionDays.AnyAsync(item =>
            item.StartDate <= today && today <= item.EndDate &&
            (item.DayType == "day_off" || item.DayType == "no_music"), cancellationToken);
        if (isDayOff)
        {
            if (_activeBreakId.HasValue)
                await CleanupBreakAsync(db, queueService,
                    scope.ServiceProvider.GetRequiredService<ISpotifyConnectPlaybackService>(),
                    _activeBreakId.Value, cancellationToken);
            var status = await BroadcastSchoolStatusIfChangedAsync(scope, cancellationToken);
            _nextDelay = await CalculateNextDelayAsync(db, status, now, cancellationToken);
            return;
        }

        var activeBreak = await db.Breaks.FirstOrDefaultAsync(item =>
            item.BreakDate == today && item.StartAt <= now && now < item.EndsAt, cancellationToken);

        if (_activeBreakId.HasValue && (activeBreak == null || activeBreak.Id != _activeBreakId))
            await CleanupBreakAsync(db, queueService,
                scope.ServiceProvider.GetRequiredService<ISpotifyConnectPlaybackService>(),
                _activeBreakId.Value, cancellationToken);

        if (activeBreak == null)
        {
            var status = await BroadcastSchoolStatusIfChangedAsync(scope, cancellationToken);
            _nextDelay = await CalculateNextDelayAsync(db, status, now, cancellationToken);
            return;
        }

        var musicEnabled = await DetermineMusicEnabledAsync(db, today, weekday, activeBreak, presentationEnabled, cancellationToken);
        if (!musicEnabled)
        {
            if (_activeBreakId.HasValue)
                await CleanupBreakAsync(db, queueService,
                    scope.ServiceProvider.GetRequiredService<ISpotifyConnectPlaybackService>(),
                    _activeBreakId.Value, cancellationToken);
            var status = await BroadcastSchoolStatusIfChangedAsync(scope, cancellationToken);
            _nextDelay = await CalculateNextDelayAsync(db, status, now, cancellationToken);
            return;
        }

        if (_activeBreakId == null)
        {
            var remainingSeconds = Math.Max(0, (int)(activeBreak.EndsAt - now).TotalSeconds);
            var approvedQueue = await db.QueueItems
                .Where(item => item.BreakId == activeBreak.Id &&
                    (item.ModerationStatus == "approved" || item.ModerationStatus == null) &&
                    item.Status != "played" && item.Status != "skipped")
                .Include(item => item.Song).ThenInclude(song => song.Artist)
                .Include(item => item.Votes)
                .ToListAsync(cancellationToken);
            if (approvedQueue.Count == 0)
            {
                var defaults = await db.DefaultSongs
                    .Include(item => item.Song).ThenInclude(song => song.Artist)
                    .Where(item => item.Song.IsActive && (!presentationEnabled || !string.IsNullOrWhiteSpace(item.Song.SongUrl)))
                    .OrderBy(item => item.Id)
                    .ToListAsync(cancellationToken);
                var existingSongIds = await db.QueueItems
                    .Where(item => item.BreakId == activeBreak.Id)
                    .Select(item => item.SongId)
                    .ToListAsync(cancellationToken);
                var nextOrder = await db.QueueItems
                    .Where(item => item.BreakId == activeBreak.Id)
                    .MaxAsync(item => (int?)item.OrderIndex, cancellationToken) + 1 ?? 1;
                foreach (var defaultSong in defaults.Where(item => !existingSongIds.Contains(item.SongId)))
                {
                    db.QueueItems.Add(new QueueItem
                    {
                        BreakId = activeBreak.Id,
                        SongId = defaultSong.SongId,
                        Song = defaultSong.Song,
                        ModerationStatus = "approved",
                        Status = QueueItemStatuses.Queued,
                        OrderIndex = nextOrder++,
                        CreatedAt = now
                    });
                }
                await db.SaveChangesAsync(cancellationToken);
                approvedQueue = await db.QueueItems
                    .Where(item => item.BreakId == activeBreak.Id &&
                        (item.ModerationStatus == "approved" || item.ModerationStatus == null) &&
                        item.Status != "played" && item.Status != "skipped")
                    .Include(item => item.Song).ThenInclude(song => song.Artist)
                    .Include(item => item.Votes)
                    .ToListAsync(cancellationToken);
            }

            var plan = breakService.CalculateBreak(activeBreak.Id, remainingSeconds, approvedQueue);
            var queueById = approvedQueue.ToDictionary(item => item.Id);

            if (presentationEnabled)
            {
                var vlcTracks = new List<LibVlcQueueTrack>();
                bool skippedAny = false;
                var candidateItems = plan.Tracks.Count > 0
                    ? plan.Tracks.Select(scheduled => queueById.TryGetValue(scheduled.QueueItemId, out var q) ? q : null).Where(q => q != null).Cast<QueueItem>().ToList()
                    : approvedQueue.OrderByDescending(q => q.Votes.Count).ThenBy(q => q.OrderIndex).ToList();

                foreach (var item in candidateItems)
                {
                    if (string.IsNullOrWhiteSpace(item.Song.SongUrl))
                    {
                        if (QueueItemStatuses.TryTransition(item, QueueItemStatuses.Skipped))
                            skippedAny = true;
                        continue;
                    }

                    vlcTracks.Add(new LibVlcQueueTrack(
                        item.Id,
                        item.SongId,
                        item.Song.SongUrl.Trim(),
                        item.Song.Title,
                        item.Song.Artist?.Name ?? "Szkolny radiowęzeł"));
                }

                if (skippedAny)
                    await db.SaveChangesAsync(cancellationToken);

                lock (_planLock)
                {
                    _activeBreakId = activeBreak.Id;
                    _currentPlan = plan;
                    _isPresentationBreakActive = true;
                    _libVlcTracks = vlcTracks;
                    _spotifyTracks = [];
                    _currentLibVlcIndex = -1;
                    _currentLibVlcQueueItemId = null;
                    _breakPlaybackHaltedByInterruption = false;
                    _lastPlayingTrackIndex = -1;
                    _queueSubmitted = false;
                }

                _logger.LogInformation(
                    "Rozpoczęto obsługę przerwy {BreakId} w trybie prezentacji (LibVLC); plan zawiera {TrackCount} utworów.",
                    activeBreak.Id,
                    vlcTracks.Count);
                await queueService.BroadcastQueueAsync(activeBreak.Id);
            }
            else
            {
                var tracks = new List<SpotifyQueueTrack>();
                foreach (var scheduled in plan.Tracks)
                {
                    if (!queueById.TryGetValue(scheduled.QueueItemId, out var item) ||
                        !IsSpotifyTrackId(item.Song.SpotifyId))
                    {
                        if (queueById.TryGetValue(scheduled.QueueItemId, out item))
                            QueueItemStatuses.TryTransition(item, QueueItemStatuses.Skipped);
                        continue;
                    }

                    tracks.Add(new SpotifyQueueTrack(
                        item.Id,
                        item.Song.SpotifyId!,
                        item.Song.Title,
                        item.Song.Artist?.Name ?? ""));
                }
                if (tracks.Count != plan.Tracks.Count)
                    await db.SaveChangesAsync(cancellationToken);

                lock (_planLock)
                {
                    _activeBreakId = activeBreak.Id;
                    _currentPlan = plan;
                    _isPresentationBreakActive = false;
                    _libVlcTracks = [];
                    _spotifyTracks = tracks;
                    _currentLibVlcIndex = -1;
                    _currentLibVlcQueueItemId = null;
                    _breakPlaybackHaltedByInterruption = false;
                    _lastPlayingTrackIndex = -1;
                    _queueSubmitted = false;
                }
                _logger.LogInformation(
                    "Rozpoczęto obsługę przerwy {BreakId}; plan zawiera {TrackCount} utworów.",
                    activeBreak.Id,
                    tracks.Count);
                var recoverySpotify = scope.ServiceProvider.GetService<ISpotifyConnectPlaybackService>();
                if (recoverySpotify != null)
                    await TryRecoverActivePlaybackAsync(db, queueService, recoverySpotify, cancellationToken);
                await queueService.BroadcastQueueAsync(activeBreak.Id);
                if (tracks.Count == 0)
                {
                    var status = await BroadcastSchoolStatusIfChangedAsync(scope, cancellationToken);
                    _nextDelay = await CalculateNextDelayAsync(db, status, now, cancellationToken);
                    return;
                }
            }
        }

        if (_isPresentationBreakActive)
        {
            await ProcessLibVlcBreakPlaybackAsync(db, queueService, localPlayer, cancellationToken);
            var status = await BroadcastSchoolStatusIfChangedAsync(scope, cancellationToken);
            _nextDelay = await CalculateNextDelayAsync(db, status, now, cancellationToken);
            return;
        }

        if (_spotifyTracks.Count == 0)
        {
            var status = await BroadcastSchoolStatusIfChangedAsync(scope, cancellationToken);
            _nextDelay = await CalculateNextDelayAsync(db, status, now, cancellationToken);
            return;
        }

        var spotify = scope.ServiceProvider.GetRequiredService<ISpotifyConnectPlaybackService>();
        if (CanAttemptSpotify())
            await SubmitQueueIfNeededAsync(db, queueService, spotify, cancellationToken);
        if (CanAttemptSpotify())
            await PollPlaybackAsync(db, queueService, spotify, cancellationToken);
        var finalStatus = await BroadcastSchoolStatusIfChangedAsync(scope, cancellationToken);
        _nextDelay = await CalculateNextDelayAsync(db, finalStatus, now, cancellationToken);
    }

    private async Task SubmitQueueIfNeededAsync(
        schoolmusicContext db,
        IQueueService queueService,
        ISpotifyConnectPlaybackService spotify,
        CancellationToken cancellationToken)
    {
        if (_queueSubmitted || _spotifyTracks.Count == 0)
            return;

        try
        {
            var plannedTracks = _spotifyTracks;
            var playableTracks = await spotify.StartPlaybackAsync(plannedTracks, cancellationToken);
            ResetSpotifyFailures();
            _queueSubmitted = true;
            _spotifyTracks = playableTracks.ToList();

            var playableQueueItemIds = playableTracks.Select(track => track.QueueItemId).ToHashSet();
            var skippedQueueItemIds = plannedTracks
                .Where(track => !playableQueueItemIds.Contains(track.QueueItemId))
                .Select(track => track.QueueItemId)
                .ToArray();
            if (skippedQueueItemIds.Length > 0)
            {
                var skippedItems = await db.QueueItems
                    .Where(item => skippedQueueItemIds.Contains(item.Id) && item.Status == QueueItemStatuses.Queued)
                    .ToListAsync(cancellationToken);
                foreach (var item in skippedItems)
                    QueueItemStatuses.TryTransition(item, QueueItemStatuses.Skipped);
                await db.SaveChangesAsync(cancellationToken);
                await queueService.BroadcastQueueAsync(_activeBreakId ?? 0);
            }

            _logger.LogInformation("Submitted {TrackCount} ordered Spotify tracks for break {BreakId}.",
                playableTracks.Count, _activeBreakId);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            RegisterSpotifyFailure(ex);
            _logger.LogWarning(ex, "Spotify Connect is unavailable; playback will be retried while the break is active.");
        }
    }

    private async Task PollPlaybackAsync(
        schoolmusicContext db,
        IQueueService queueService,
        ISpotifyConnectPlaybackService spotify,
        CancellationToken cancellationToken)
    {
        SpotifyPlaybackSnapshot snapshot;
        try
        {
            snapshot = await spotify.GetPlaybackStateAsync(cancellationToken);
            ResetSpotifyFailures();
            if (!snapshot.DeviceAvailable)
                _queueSubmitted = false;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            _queueSubmitted = false;
            RegisterSpotifyFailure(ex);
            _logger.LogWarning(ex, "Spotify playback state is unavailable; playback will be retried during this break.");
            snapshot = new SpotifyPlaybackSnapshot(false, false, false, null, null, null, 0, 0, 0, null);
        }

        var currentIndex = snapshot.SpotifyTrackId == null
            ? -1
            : _spotifyTracks.FindIndex(track => SpotifyId(track.SpotifyId) == snapshot.SpotifyTrackId);
        if (currentIndex >= 0)
            await UpdateQueuePlaybackStateAsync(db, queueService, currentIndex, snapshot, cancellationToken);

        var status = new PlayerStatusDto(
            snapshot.IsPlaying,
            snapshot.IsPaused,
            snapshot.Volume,
            snapshot.Volume == 0,
            snapshot.SpotifyTrackId == null ? "None" : "SpotifyConnect",
            snapshot.Title,
            snapshot.Artist,
            snapshot.ProgressMs,
            snapshot.DurationMs);
        await BroadcastPlayerStatusAsync(status, cancellationToken);
    }

    private async Task BroadcastPlayerStatusAsync(PlayerStatusDto status, CancellationToken cancellationToken)
    {
        if (_lastPlayerStatus == status)
            return;

        if (_hubContext.Clients?.All is { } allClients)
            await allClients.SendAsync("PlaybackStatusChanged", status, cancellationToken);
        if (_hubContext.Clients?.Group(QueueHub.KioskGroup) is { } kioskGroup)
            await kioskGroup.SendAsync("NowPlayingChanged", status, cancellationToken);
        _lastPlayerStatus = status;
    }

    private async Task UpdateQueuePlaybackStateAsync(
        schoolmusicContext db,
        IQueueService queueService,
        int currentIndex,
        SpotifyPlaybackSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var queueIds = _spotifyTracks.Select(track => track.QueueItemId).ToArray();
        var items = await db.QueueItems.Where(item => queueIds.Contains(item.Id)).ToDictionaryAsync(item => item.Id, cancellationToken);
        var changed = false;

        var firstUnobserved = _lastPlayingTrackIndex < 0 ? 0 : _lastPlayingTrackIndex + 1;
        for (var index = firstUnobserved; index < currentIndex; index++)
        {
            if (items.TryGetValue(_spotifyTracks[index].QueueItemId, out var skipped) &&
                QueueItemStatuses.TryTransition(skipped, QueueItemStatuses.Skipped))
            {
                changed = true;
            }
        }
        if (_lastPlayingTrackIndex >= 0 && _lastPlayingTrackIndex < currentIndex &&
            items.TryGetValue(_spotifyTracks[_lastPlayingTrackIndex].QueueItemId, out var finished) &&
            QueueItemStatuses.TryTransition(finished, QueueItemStatuses.Played))
        {
            changed = true;
        }

        var current = _spotifyTracks[currentIndex];
        if (items.TryGetValue(current.QueueItemId, out var playing))
        {
            if (QueueItemStatuses.TryTransition(playing, QueueItemStatuses.Playing))
            {
                changed = true;
            }
        }

        var playbackState = await db.PlaybackStates.FirstOrDefaultAsync(state => state.Id == 1, cancellationToken);
        if (playbackState == null)
        {
            playbackState = new PlaybackState { Id = 1 };
            db.PlaybackStates.Add(playbackState);
        }
        playbackState.CurrentQueueItemId = current.QueueItemId;
        playbackState.StartedAt = _timeProvider.GetUtcNow().UtcDateTime.AddMilliseconds(-snapshot.ProgressMs);
        playbackState.IsPaused = snapshot.IsPaused;
        playbackState.UpdatedAt = _timeProvider.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
        _lastPlayingTrackIndex = currentIndex;

        if (changed)
            await queueService.BroadcastQueueAsync(_activeBreakId ?? 0);
    }

    private async Task RetryPauseAsync(ISpotifyConnectPlaybackService spotify, CancellationToken cancellationToken)
    {
        try
        {
            await spotify.PauseAsync(cancellationToken);
            _pausePending = false;
            ResetSpotifyFailures();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            RegisterSpotifyFailure(ex);
            _logger.LogWarning(ex, "Spotify pause is pending and will be retried.");
        }
    }

    private async Task PauseSpotifyForLocalPlaybackAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var spotify = services.GetService<ISpotifyConnectPlaybackService>();
        if (spotify == null || !CanAttemptSpotify())
            return;

        try
        {
            await spotify.PauseAsync(cancellationToken);
            _pausePending = false;
            ResetSpotifyFailures();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            _pausePending = true;
            RegisterSpotifyFailure(ex);
            _logger.LogWarning(ex, "Could not pause Spotify for local playback; pause will be retried.");
        }
    }

    private async Task ProcessLibVlcBreakPlaybackAsync(
        schoolmusicContext db,
        IQueueService queueService,
        IAudioPlayerService? localPlayer,
        CancellationToken cancellationToken)
    {
        bool blocked;
        int? currentQueueItemId;
        int nextSearchStart;
        List<LibVlcQueueTrack> tracks;
        int? activeBreakId;

        lock (_planLock)
        {
            blocked = _pendingManualStart || _manualPlaybackOverride || _breakPlaybackHaltedByInterruption;
            currentQueueItemId = _currentLibVlcQueueItemId;
            nextSearchStart = _currentLibVlcIndex + 1;
            tracks = _libVlcTracks;
            activeBreakId = _activeBreakId;
        }

        if (blocked || localPlayer == null || tracks.Count == 0)
            return;

        var playerStatus = localPlayer.GetStatus();
        if (currentQueueItemId.HasValue)
        {
            if (playerStatus.Source != "None")
            {
                var playback = await db.PlaybackStates.FirstOrDefaultAsync(state => state.Id == 1, cancellationToken);
                if (playback != null && playback.IsPaused != playerStatus.IsPaused)
                {
                    playback.IsPaused = playerStatus.IsPaused;
                    playback.UpdatedAt = _timeProvider.GetUtcNow().UtcDateTime;
                    await db.SaveChangesAsync(cancellationToken);
                }
                await BroadcastPlayerStatusAsync(playerStatus, cancellationToken);
                return;
            }

            var finishedItem = await db.QueueItems.FindAsync([currentQueueItemId.Value], cancellationToken);
            if (finishedItem != null && QueueItemStatuses.TryTransition(finishedItem, QueueItemStatuses.Played))
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            await ClearPlaybackStateAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);

            lock (_planLock)
            {
                _currentLibVlcQueueItemId = null;
            }
            if (activeBreakId.HasValue)
                await queueService.BroadcastQueueAsync(activeBreakId.Value);
        }

        for (var index = nextSearchStart; index < tracks.Count; index++)
        {
            lock (_planLock)
            {
                if (_pendingManualStart || _manualPlaybackOverride || _breakPlaybackHaltedByInterruption)
                    return;
                _currentLibVlcIndex = index;
            }

            var candidate = tracks[index];
            var dbItem = await db.QueueItems.FindAsync([candidate.QueueItemId], cancellationToken);
            if (dbItem == null || dbItem.Status != QueueItemStatuses.Queued)
                continue;

            var playResult = await localPlayer.PlayFileOrUrlAsync(candidate.SongUrl, candidate.Title, candidate.Artist);
            if (playResult is not { Success: true })
            {
                _logger.LogWarning(
                    "Nie udało się odtworzyć utworu {Title} ({SongUrl}) przez LibVLC: {Reason}",
                    candidate.Title,
                    candidate.SongUrl,
                    playResult?.Message ?? "Nieznany błąd odtwarzacza");
                QueueItemStatuses.TryTransition(dbItem, QueueItemStatuses.Skipped);
                await db.SaveChangesAsync(cancellationToken);
                if (activeBreakId.HasValue)
                    await queueService.BroadcastQueueAsync(activeBreakId.Value);
                continue;
            }

            QueueItemStatuses.TryTransition(dbItem, QueueItemStatuses.Playing);
            var playback = await db.PlaybackStates.FirstOrDefaultAsync(state => state.Id == 1, cancellationToken);
            if (playback == null)
            {
                playback = new PlaybackState { Id = 1 };
                db.PlaybackStates.Add(playback);
            }
            var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
            playback.CurrentQueueItemId = dbItem.Id;
            playback.StartedAt = utcNow;
            playback.IsPaused = false;
            playback.UpdatedAt = utcNow;
            await db.SaveChangesAsync(cancellationToken);

            lock (_planLock)
            {
                _currentLibVlcQueueItemId = dbItem.Id;
            }

            if (activeBreakId.HasValue)
                await queueService.BroadcastQueueAsync(activeBreakId.Value);
            await BroadcastPlayerStatusAsync(localPlayer.GetStatus(), cancellationToken);
            _logger.LogInformation(
                "Rozpoczęto odtwarzanie utworu {Title} przez LibVLC (kolejka {QueueItemId}).",
                candidate.Title,
                dbItem.Id);
            return;
        }

        await BroadcastPlayerStatusAsync(playerStatus, cancellationToken);
    }

    private async Task MarkQueueItemFinishedAndClearStateAsync(
        int queueItemId,
        string targetStatus,
        int? breakId,
        CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
        var queueService = scope.ServiceProvider.GetRequiredService<IQueueService>();

        var item = await db.QueueItems.FindAsync([queueItemId], cancellationToken);
        if (item != null && QueueItemStatuses.TryTransition(item, targetStatus))
        {
            await ClearPlaybackStateAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await queueService.BroadcastQueueAsync(breakId ?? item.BreakId);
        }
        else
        {
            await ClearPlaybackStateAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task ClearPlaybackStateAsync(schoolmusicContext db, CancellationToken cancellationToken)
    {
        var playback = await db.PlaybackStates.FirstOrDefaultAsync(state => state.Id == 1, cancellationToken);
        if (playback != null)
        {
            playback.CurrentQueueItemId = null;
            playback.StartedAt = null;
            playback.IsPaused = false;
            playback.UpdatedAt = _timeProvider.GetUtcNow().UtcDateTime;
        }
    }

    private async Task CleanupBreakAsync(
        schoolmusicContext db,
        IQueueService queueService,
        ISpotifyConnectPlaybackService spotify,
        int breakId,
        CancellationToken cancellationToken)
    {
        bool wasPresentationBreak;
        bool shouldStopLocalBreakAudio;
        lock (_planLock)
        {
            wasPresentationBreak = _isPresentationBreakActive;
            shouldStopLocalBreakAudio = wasPresentationBreak && !_manualPlaybackOverride && _currentLibVlcQueueItemId.HasValue;
        }

        if (wasPresentationBreak)
        {
            if (shouldStopLocalBreakAudio && _audioPlayer != null && _audioPlayer.GetStatus().Source != "None")
            {
                await _audioPlayer.StopAsync();
            }
        }
        else
        {
            var pauseSucceeded = false;
            try
            {
                await spotify.PauseAsync(cancellationToken);
                _pausePending = false;
                pauseSucceeded = true;
                ResetSpotifyFailures();
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                _pausePending = true;
                RegisterSpotifyFailure(ex);
                _logger.LogWarning(ex, "Could not pause Spotify at break end; pause will be retried.");
            }

            if (pauseSucceeded && _lastPlayerStatus is { Source: "SpotifyConnect" } previous)
                await BroadcastPlayerStatusAsync(previous with { IsPlaying = false, IsPaused = true }, cancellationToken);
        }

        try
        {
            await queueService.ArchiveBreakAsync(breakId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not archive break {BreakId}.", breakId);
        }

        await ClearPlaybackStateAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        lock (_planLock)
        {
            _activeBreakId = null;
            _currentPlan = null;
            _isPresentationBreakActive = false;
            _libVlcTracks = [];
            _spotifyTracks = [];
            _currentLibVlcIndex = -1;
            _currentLibVlcQueueItemId = null;
            _breakPlaybackHaltedByInterruption = false;
            _lastPlayingTrackIndex = -1;
            _queueSubmitted = false;
        }
        _logger.LogInformation("Zakończono obsługę przerwy {BreakId}.", breakId);
    }

    private async Task<SystemStatusDto> BroadcastSchoolStatusIfChangedAsync(IServiceScope scope, CancellationToken cancellationToken)
    {
        var status = await scope.ServiceProvider.GetRequiredService<ISystemStatusService>()
            .GetStatusAsync(cancellationToken);
        if (_lastKioskStatus == null || HasKioskStatusChanged(_lastKioskStatus, status))
        {
            await _hubContext.Clients.Group(QueueHub.KioskGroup)
                .SendAsync("SchoolStatusChanged", status, cancellationToken);
            _lastKioskStatus = status;
        }
        return status;
    }

    private async Task ReconcileStartupStateAsync(
        schoolmusicContext db,
        IQueueService queueService,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var interruptedEvents = await db.SpecialEvents
            .Where(item => item.EventStatus == "playing")
            .ToListAsync(cancellationToken);
        var localPlaybackActive = interruptedEvents.Count > 0 &&
            _audioPlayer?.GetStatus()?.Source is not null and not "None";
        if (!localPlaybackActive)
        {
            foreach (var interruptedEvent in interruptedEvents)
            {
                interruptedEvent.EventStatus = interruptedEvent.StartsAt >= now.AddMinutes(-15)
                    ? "pending"
                    : "done";
                _logger.LogWarning(
                    "Recovered interrupted special event {EventId} with status {EventStatus}.",
                    interruptedEvent.Id,
                    interruptedEvent.EventStatus);
            }
        }

        var playback = await db.PlaybackStates
            .Include(item => item.CurrentQueueItem!)
                .ThenInclude(item => item.Break)
            .FirstOrDefaultAsync(item => item.Id == 1, cancellationToken);
        var playbackBreak = playback?.CurrentQueueItem?.Break;
        if (playback != null && playbackBreak != null &&
            (playbackBreak.BreakDate < DateOnly.FromDateTime(now) || playbackBreak.EndsAt <= now))
        {
            _logger.LogWarning(
                "Archiving stale playback state for ended break {BreakId} during scheduler startup.",
                playbackBreak.Id);
            await queueService.ArchiveBreakAsync(playbackBreak.Id);
            playback.CurrentQueueItemId = null;
            playback.StartedAt = null;
            playback.IsPaused = false;
            playback.UpdatedAt = _timeProvider.GetUtcNow().UtcDateTime;
        }

        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(cancellationToken);
    }

    private async Task TryRecoverActivePlaybackAsync(
        schoolmusicContext db,
        IQueueService queueService,
        ISpotifyConnectPlaybackService spotify,
        CancellationToken cancellationToken)
    {
        var playback = await db.PlaybackStates.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == 1, cancellationToken);
        if (playback?.CurrentQueueItemId is not int currentQueueItemId)
            return;

        var persistedItem = await db.QueueItems.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == currentQueueItemId, cancellationToken);
        if (persistedItem?.Status != QueueItemStatuses.Playing)
            return;

        try
        {
            var snapshot = await spotify.GetPlaybackStateAsync(cancellationToken);
            ResetSpotifyFailures();
            if (!snapshot.DeviceAvailable || string.IsNullOrWhiteSpace(snapshot.SpotifyTrackId))
                return;

            var currentIndex = _spotifyTracks.FindIndex(item =>
                item.QueueItemId == persistedItem.Id &&
                SpotifyId(item.SpotifyId) == snapshot.SpotifyTrackId);
            if (currentIndex < 0)
                return;

            _queueSubmitted = true;
            _lastPlayingTrackIndex = currentIndex;
            await UpdateQueuePlaybackStateAsync(db, queueService, currentIndex, snapshot, cancellationToken);
            _logger.LogInformation(
                "Recovered Spotify playback for queue item {QueueItemId} in break {BreakId}.",
                persistedItem.Id,
                persistedItem.BreakId);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            RegisterSpotifyFailure(ex);
            _logger.LogWarning(ex, "Could not reconcile Spotify playback during scheduler startup.");
        }
    }

    private bool CanAttemptSpotify()
    {
        lock (_planLock)
        {
            return !_spotifyRetryBlocked && _timeProvider.GetUtcNow() >= _nextSpotifyAttemptAtUtc;
        }
    }

    private void RegisterSpotifyFailure(Exception exception)
    {
        lock (_planLock)
        {
            if (exception is SpotifyPlaybackException { StatusCode: 401 or 403 })
            {
                _spotifyRetryBlocked = true;
                _nextSpotifyAttemptAtUtc = DateTimeOffset.MaxValue;
                _logger.LogError(
                    "Automatic Spotify retries were blocked after HTTP {StatusCode}; an administrator must reconnect or fix permissions.",
                    ((SpotifyPlaybackException)exception).StatusCode);
                return;
            }

            _spotifyFailureCount = Math.Min(_spotifyFailureCount + 1, 6);
            var delay = exception is SpotifyPlaybackException { StatusCode: 429 } rateLimit
                ? rateLimit.RetryAfter ?? TimeSpan.FromMinutes(1)
                : TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, _spotifyFailureCount)));
            delay = TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, 300));
            _nextSpotifyAttemptAtUtc = _timeProvider.GetUtcNow().Add(delay);
        }
    }

    private void ResetSpotifyFailures()
    {
        lock (_planLock)
        {
            _spotifyFailureCount = 0;
            _nextSpotifyAttemptAtUtc = DateTimeOffset.MinValue;
        }
    }

    private async Task<TimeSpan> CalculateNextDelayAsync(
        schoolmusicContext db,
        SystemStatusDto status,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (_activeBreakId.HasValue || _localPlaybackActive || _pausePending || _resumePending || status.CurrentState == SchoolState.Break)
        {
            return TimeSpan.FromSeconds(5);
        }

        try
        {
            DateTime? nextTargetTime = status.NextBreakStartsAt;

            var nextEventTime = await db.SpecialEvents
                .Where(e => e.EventStatus == "pending" && e.StartsAt > now)
                .OrderBy(e => e.StartsAt)
                .Select(e => (DateTime?)e.StartsAt)
                .FirstOrDefaultAsync(cancellationToken);

            if (nextEventTime.HasValue)
            {
                if (!nextTargetTime.HasValue || nextEventTime.Value < nextTargetTime.Value)
                {
                    nextTargetTime = nextEventTime.Value;
                }
            }

            if (nextTargetTime.HasValue)
            {
                var secondsToTarget = (nextTargetTime.Value - now).TotalSeconds;
                if (secondsToTarget <= 15)
                {
                    return TimeSpan.FromSeconds(5);
                }

                var delaySeconds = Math.Clamp(secondsToTarget - 10, 5, 60);
                return TimeSpan.FromSeconds(delaySeconds);
            }

            return TimeSpan.FromMinutes(2);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to calculate adaptive delay; falling back to 5 seconds.");
            return TimeSpan.FromSeconds(5);
        }
    }

    public override void Dispose()
    {
        if (_audioPlayer != null)
        {
            _audioPlayer.MediaEnded -= OnLocalMediaEnded;
        }
        base.Dispose();
        _wakeUpSignal.Writer.TryComplete();
    }

    private static bool HasKioskStatusChanged(SystemStatusDto previous, SystemStatusDto current) =>
        previous.CurrentState != current.CurrentState ||
        previous.BreakEndsAt != current.BreakEndsAt ||
        previous.NextBreakStartsAt != current.NextBreakStartsAt ||
        previous.CurrentBreakNumber != current.CurrentBreakNumber ||
        previous.NextBreakNumber != current.NextBreakNumber ||
        previous.MusicEnabled != current.MusicEnabled ||
        previous.MuteReason != current.MuteReason ||
        previous.NowPlaying?.QueueItemId != current.NowPlaying?.QueueItemId ||
        previous.NowPlaying?.IsPaused != current.NowPlaying?.IsPaused;

    private static async Task<bool> DetermineMusicEnabledAsync(
        schoolmusicContext db,
        DateOnly today,
        sbyte weekday,
        Break breakEntity,
        bool presentationEnabled,
        CancellationToken cancellationToken)
    {
        var exceptionBreak = await db.ExceptionBreaks.FirstOrDefaultAsync(item =>
            item.BreakDate == today && item.BreakNumber == breakEntity.BreakNumber, cancellationToken);
        if (exceptionBreak != null)
            return exceptionBreak.MusicEnabled;

        if (presentationEnabled)
            return breakEntity.MusicEnabled;

        var weeklyBreak = await db.WeeklyBreakSettings.FirstOrDefaultAsync(item =>
            item.Weekday == weekday && item.BreakNumber == breakEntity.BreakNumber, cancellationToken);
        if (weeklyBreak != null)
            return weeklyBreak.MusicEnabled;

        var weeklySchedule = await db.WeeklySchedules.FirstOrDefaultAsync(item =>
            item.Weekday == weekday, cancellationToken);
        return weeklySchedule?.MusicEnabled ?? breakEntity.MusicEnabled;
    }

    private static bool IsSpotifyTrackId(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        SpotifyId(value).Length is >= 10 and <= 64 &&
        SpotifyId(value).All(char.IsAsciiLetterOrDigit);

    private static string SpotifyId(string value) =>
        value.StartsWith("spotify:track:", StringComparison.Ordinal)
            ? value["spotify:track:".Length..]
            : value;
}
