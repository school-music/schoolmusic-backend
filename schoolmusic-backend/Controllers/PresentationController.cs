using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using schoolmusic_backend.Configuration;
using schoolmusic_backend.Extensions;
using schoolmusic_backend.Models;
using schoolmusic_backend.Services;

namespace schoolmusic_backend.Controllers;

public sealed record PresentationStatusResponseDto(
    bool Enabled,
    bool DatabaseOnlyTracks,
    bool CloseVotingOnBreakStart,
    bool IgnoreSongCooldown,
    bool IsBreakActive,
    int? ActiveBreakId,
    PlayerStatusDto PlayerStatus
);

public sealed record PresentationSpotifySearchItemDto(
    string Title,
    string Artist,
    string ArtistName,
    string? Cover,
    int DurationMs,
    string ExternalId,
    string SpotifyId,
    string Source,
    string? PreviewUrl,
    bool InDatabase,
    int? DatabaseSongId,
    bool HasPlayableUrl
);

public sealed record ImportPresentationSpotifyTrackDto(string SpotifyId, string? SongUrl = null);

public sealed record ImportedPresentationSongDto(
    int Id,
    string Title,
    string ArtistName,
    string? SpotifyId,
    string? Cover,
    int DurationMs,
    string? SongUrl
);

public sealed record ScheduledAudioItemDto(
    int Id,
    string? Title,
    string FileName,
    string FileUrl,
    DateTime StartsAt,
    string EventStatus
);

public sealed class ScheduleAudioUploadFormDto
{
    public IFormFile File { get; set; } = null!;
    public string? Title { get; set; }
    public DateTime StartsAt { get; set; }
}

/// <summary>
/// Zarządza trybem prezentacji radiowęzła (odtwarzanie przez LibVLC, wyszukiwanie Spotify i harmonogram plików muzycznych).
/// </summary>
[ApiController]
[Route("api/presentation")]
[Authorize]
[Produces("application/json")]
public sealed class PresentationController(
    IPresentationModeService presentationMode,
    IAudioPlayerService audioPlayer,
    IBreakSchedulerService? scheduler = null,
    ISystemStatusService? statusService = null,
    ISongSourceService? songSource = null,
    schoolmusicContext? db = null,
    IOptions<AudioOptions>? audioOptions = null,
    TimeProvider? timeProvider = null,
    ISpotifyConnectPlaybackService? spotifyPlayback = null,
    ILogger<PresentationController>? logger = null) : ControllerBase
{
    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".ogg", ".flac", ".m4a"
    };

    /// <summary>
    /// Pobiera bieżący stan trybu prezentacji oraz lokalnego odtwarzacza LibVLC.
    /// </summary>
    [HttpGet]
    [AllowAnonymous]
    [ProducesResponseType<PresentationStatusResponseDto>(StatusCodes.Status200OK)]
    public ActionResult<PresentationStatusResponseDto> GetStatus() => Ok(BuildResponse());

    /// <summary>
    /// Włącza, wyłącza lub konfiguruje tryb prezentacji bez konieczności restartu serwera.
    /// </summary>
    [HttpPut]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PresentationStatusResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public ActionResult<PresentationStatusResponseDto> Update([FromBody] UpdatePresentationModeDto dto)
    {
        presentationMode.Update(dto);
        statusService?.InvalidateScheduleCache();
        scheduler?.NotifyScheduleChanged();
        return Ok(BuildResponse());
    }

    /// <summary>
    /// Wyszukuje utwory bezpośrednio w Spotify API na potrzeby panelu prezentacji (niezależnie od blokady DatabaseOnlyTracks).
    /// </summary>
    [HttpGet("spotify/search")]
    [Authorize]
    [ProducesResponseType<IReadOnlyList<PresentationSpotifySearchItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SearchSpotify([FromQuery] string? q = null, [FromQuery] int limit = 10, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(q))
        {
            return this.Create(StatusCodes.Status400BadRequest, "Parametr q jest wymagany.");
        }

        if (songSource == null || !songSource.IsConfigured)
        {
            return this.Create(
                StatusCodes.Status503ServiceUnavailable,
                "Wyszukiwanie Spotify jest niedostępne. Skonfiguruj Spotify:ClientId i Spotify:ClientSecret w backendzie.");
        }

        var tracks = (await songSource.SearchTracksAsync(q.Trim(), Math.Clamp(limit, 1, 10))).ToList();
        var spotifyIds = tracks
            .Select(t => SpotifyTrackImporter.NormalizeSpotifyTrackId(t.ExternalId))
            .Distinct()
            .ToList();

        var existingMap = new Dictionary<string, (int Id, bool HasUrl)>(StringComparer.OrdinalIgnoreCase);
        if (db != null && spotifyIds.Count > 0)
        {
            var existingSongs = await db.Songs
                .AsNoTracking()
                .Where(s => s.SpotifyId != null && spotifyIds.Contains(s.SpotifyId))
                .Select(s => new { s.Id, s.SpotifyId, HasUrl = !string.IsNullOrWhiteSpace(s.SongUrl) })
                .ToListAsync(cancellationToken);

            foreach (var item in existingSongs)
            {
                if (!string.IsNullOrWhiteSpace(item.SpotifyId))
                {
                    existingMap[item.SpotifyId] = (item.Id, item.HasUrl);
                }
            }
        }

        var result = tracks.Select(track =>
        {
            var normalizedId = SpotifyTrackImporter.NormalizeSpotifyTrackId(track.ExternalId);
            var exists = existingMap.TryGetValue(normalizedId, out var dbInfo);
            return new PresentationSpotifySearchItemDto(
                Title: track.Title,
                Artist: track.ArtistName,
                ArtistName: track.ArtistName,
                Cover: track.CoverUrl,
                DurationMs: track.DurationMs,
                ExternalId: normalizedId,
                SpotifyId: normalizedId,
                Source: track.Source,
                PreviewUrl: track.PreviewUrl,
                InDatabase: exists,
                DatabaseSongId: exists ? dbInfo.Id : null,
                HasPlayableUrl: (exists && dbInfo.HasUrl) || !string.IsNullOrWhiteSpace(track.PreviewUrl));
        }).ToList();

        return Ok(result);
    }

    /// <summary>
    /// Importuje wybrany utwór ze Spotify do tabeli songs (z opcjonalnym adresem audio SongUrl).
    /// </summary>
    [HttpPost("spotify/import")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<ImportedPresentationSongDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ImportSpotifyTrack([FromBody] ImportPresentationSpotifyTrackDto dto, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(dto.SpotifyId))
        {
            return this.Create(StatusCodes.Status400BadRequest, "Identyfikator SpotifyId jest wymagany.");
        }

        if (db == null || songSource == null || !songSource.IsConfigured)
        {
            return this.Create(
                StatusCodes.Status503ServiceUnavailable,
                "Import ze Spotify wymaga skonfigurowanego Spotify:ClientId i Spotify:ClientSecret.");
        }

        var song = await SpotifyTrackImporter.GetOrImportAsync(db, songSource, dto.SpotifyId);
        if (song == null)
        {
            return this.Create(StatusCodes.Status404NotFound, "Nie znaleziono utworu w Spotify.");
        }

        if (!string.IsNullOrWhiteSpace(dto.SongUrl))
        {
            song.SongUrl = dto.SongUrl.Trim();
            await db.SaveChangesAsync(cancellationToken);
        }

        return Ok(new ImportedPresentationSongDto(
            Id: song.Id,
            Title: song.Title,
            ArtistName: song.Artist?.Name ?? "Nieznany wykonawca",
            SpotifyId: song.SpotifyId,
            Cover: song.Cover,
            DurationMs: song.DurationMs,
            SongUrl: song.SongUrl));
    }

    /// <summary>
    /// Pobiera listę zaplanowanych i odtworzonych plików muzycznych (MP3/audio) z tabeli special_event.
    /// </summary>
    [HttpGet("scheduled-audio")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<IReadOnlyList<ScheduledAudioItemDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetScheduledAudio(CancellationToken cancellationToken = default)
    {
        if (db == null)
        {
            return this.Create(StatusCodes.Status503ServiceUnavailable, "Baza danych nie jest dostępna.");
        }

        var events = await db.SpecialEvents
            .AsNoTracking()
            .OrderBy(e => e.EventStatus == "pending" ? 0 : e.EventStatus == "playing" ? 1 : 2)
            .ThenBy(e => e.StartsAt)
            .ToListAsync(cancellationToken);

        var items = events
            .Where(e => IsAudioMedia(e.FileUrl))
            .Select(MapScheduledAudio)
            .ToList();

        return Ok(items);
    }

    /// <summary>
    /// Wgrywa plik muzyczny (MP3/audio) i planuje jego automatyczne uruchomienie przez scheduler o wskazanej dacie i godzinie.
    /// </summary>
    [HttpPost("schedule-audio")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(100_000_000)]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<ScheduledAudioItemDto>(StatusCodes.Status201Created)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> ScheduleAudio([FromForm] ScheduleAudioUploadFormDto form, CancellationToken cancellationToken = default)
    {
        if (db == null)
        {
            return this.Create(StatusCodes.Status503ServiceUnavailable, "Baza danych nie jest dostępna.");
        }

        var file = form.File;
        if (file == null || file.Length == 0)
        {
            return this.Create(StatusCodes.Status400BadRequest, "Nie przesłano pliku muzycznego.");
        }

        var extension = Path.GetExtension(file.FileName);
        if (!SupportedAudioExtensions.Contains(extension))
        {
            return this.Create(StatusCodes.Status400BadRequest, "Obsługiwane są wyłącznie pliki muzyczne (.mp3, .wav, .ogg, .flac, .m4a).");
        }

        if (form.StartsAt == default)
        {
            return this.Create(StatusCodes.Status400BadRequest, "Data i godzina uruchomienia są wymagane.");
        }

        var path = await AudioPlayerService.SaveUploadedFileAsync(file, audioOptions?.Value, cancellationToken);
        var title = string.IsNullOrWhiteSpace(form.Title)
            ? Path.GetFileNameWithoutExtension(file.FileName)
            : form.Title.Trim();

        var ev = new SpecialEvent
        {
            Title = title,
            FileUrl = path,
            StartsAt = ToSchoolLocalTime(form.StartsAt),
            EventStatus = "pending"
        };

        db.SpecialEvents.Add(ev);
        await db.SaveChangesAsync(cancellationToken);
        scheduler?.NotifyScheduleChanged();

        return StatusCode(StatusCodes.Status201Created, MapScheduledAudio(ev));
    }

    /// <summary>
    /// Natychmiast uruchamia wcześniej zaplanowany plik muzyczny przez LibVLC.
    /// </summary>
    [HttpPost("scheduled-audio/{id:int}/play-now")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> PlayScheduledAudioNow(int id, CancellationToken cancellationToken = default)
    {
        if (db == null)
        {
            return this.Create(StatusCodes.Status503ServiceUnavailable, "Baza danych nie jest dostępna.");
        }

        var ev = await db.SpecialEvents.FindAsync([id], cancellationToken);
        if (ev == null)
        {
            return this.Create(StatusCodes.Status404NotFound, "Nie znaleziono zaplanowanego pliku muzycznego.");
        }

        scheduler?.BeginPendingManualPlayback();
        try
        {
            if (spotifyPlayback != null)
            {
                try
                {
                    await spotifyPlayback.PauseAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException)
                {
                    logger?.LogWarning(ex, "Nie udało się wstrzymać Spotify przed uruchomieniem pliku muzycznego.");
                }
            }

            var result = await audioPlayer.PlayFileOrUrlAsync(ev.FileUrl, ev.Title ?? "Plik muzyczny", "Prezentacja");
            if (!result.Success)
            {
                scheduler?.CancelPendingManualPlayback();
                return this.Create(result.StatusCode, result.Message ?? "Nie udało się uruchomić pliku muzycznego.");
            }

            ev.EventStatus = "done";
            await db.SaveChangesAsync(cancellationToken);
            if (scheduler != null)
            {
                await scheduler.CommitManualPlaybackAsync(resumeBreakAfterPlayback: false, cancellationToken);
            }

            return StatusCode(result.StatusCode, result.Data);
        }
        catch
        {
            scheduler?.CancelPendingManualPlayback();
            throw;
        }
    }

    /// <summary>
    /// Usuwa zaplanowany plik muzyczny (i powiązany wgrany plik z katalogu nagrań).
    /// </summary>
    [HttpDelete("scheduled-audio/{id:int}")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<DeleteSpecialEventResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> DeleteScheduledAudio(int id, CancellationToken cancellationToken = default)
    {
        if (db == null)
        {
            return this.Create(StatusCodes.Status503ServiceUnavailable, "Baza danych nie jest dostępna.");
        }

        var ev = await db.SpecialEvents.FindAsync([id], cancellationToken);
        if (ev == null)
        {
            return this.Create(StatusCodes.Status404NotFound, "Nie znaleziono zaplanowanego pliku muzycznego.");
        }

        var filePath = ev.FileUrl;
        db.SpecialEvents.Remove(ev);
        await db.SaveChangesAsync(cancellationToken);
        scheduler?.NotifyScheduleChanged();

        TryDeleteRecordedFileIfUnused(filePath);

        return Ok(new DeleteSpecialEventResponseDto("Usunięto zaplanowany plik muzyczny.", id));
    }

    private void TryDeleteRecordedFileIfUnused(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || db == null)
        {
            return;
        }

        try
        {
            var recordingsDir = Path.GetFullPath(AudioPlayerService.ResolveRecordingsDirectory(audioOptions?.Value));
            var fullPath = Path.GetFullPath(filePath);
            if (!fullPath.StartsWith(recordingsDir, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (db.SpecialEvents.Any(e => e.FileUrl == filePath))
            {
                return;
            }

            if (System.IO.File.Exists(fullPath))
            {
                System.IO.File.Delete(fullPath);
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Nie udało się usunąć wgranego pliku muzycznego: {Path}", filePath);
        }
    }

    private DateTime ToSchoolLocalTime(DateTime value)
    {
        var tz = (timeProvider ?? TimeProvider.System).LocalTimeZone;
        if (value.Kind == DateTimeKind.Unspecified)
        {
            return value;
        }
        if (value.Kind == DateTimeKind.Utc)
        {
            return TimeZoneInfo.ConvertTimeFromUtc(value, tz);
        }

        return TimeZoneInfo.ConvertTime(new DateTimeOffset(value), tz).DateTime;
    }

    private static bool IsAudioMedia(string? pathOrUrl)
    {
        if (string.IsNullOrWhiteSpace(pathOrUrl))
        {
            return false;
        }

        var trimmed = pathOrUrl.Trim();
        var ext = Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? Path.GetExtension(uri.AbsolutePath)
            : Path.GetExtension(trimmed);

        return SupportedAudioExtensions.Contains(ext);
    }

    private static ScheduledAudioItemDto MapScheduledAudio(SpecialEvent ev) =>
        new(
            Id: ev.Id,
            Title: ev.Title,
            FileName: Path.GetFileName(ev.FileUrl),
            FileUrl: ev.FileUrl,
            StartsAt: ev.StartsAt,
            EventStatus: ev.EventStatus);

    private PresentationStatusResponseDto BuildResponse()
    {
        var snapshot = presentationMode.GetSnapshot();
        var activeBreakId = scheduler?.GetActiveBreakId();
        return new PresentationStatusResponseDto(
            Enabled: snapshot.Enabled,
            DatabaseOnlyTracks: snapshot.DatabaseOnlyTracks,
            CloseVotingOnBreakStart: snapshot.CloseVotingOnBreakStart,
            IgnoreSongCooldown: snapshot.IgnoreSongCooldown,
            IsBreakActive: activeBreakId.HasValue,
            ActiveBreakId: activeBreakId,
            PlayerStatus: audioPlayer.GetStatus());
    }
}
