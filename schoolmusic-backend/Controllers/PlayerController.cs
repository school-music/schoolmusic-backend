using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using schoolmusic_backend.Configuration;
using schoolmusic_backend.Extensions;
using schoolmusic_backend.Models;
using schoolmusic_backend.Services;

namespace schoolmusic_backend.Controllers;

public sealed record SetVolumeDto(int Volume);
public sealed record SeekPlayerDto(long PositionMs);
public sealed record PlaySongDto(bool InterruptCurrentPlayback = true, bool ResumeBreakAfterPlayback = false);
public sealed record PlayFileDto(string PathOrUrl, string? Title, string? Artist)
{
    public bool InterruptCurrentPlayback { get; init; } = true;
    public bool ResumeBreakAfterPlayback { get; init; } = false;
}

public sealed record PlayMp4Dto(
    string PathOrUrl,
    string? Title = null,
    string? Artist = null,
    bool InterruptCurrentPlayback = true,
    bool ResumeBreakAfterPlayback = false
);

public sealed record SkipTrackResponseDto(bool Success, PlayerStatusDto PlayerStatus);

public sealed class UploadAndPlayFormDto
{
    public IFormFile File { get; set; } = null!;
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public bool InterruptCurrentPlayback { get; set; } = true;
    public bool ResumeBreakAfterPlayback { get; set; } = false;
}

/// <summary>
/// Kontroler sterowania odtwarzaczem radiowęzła szkolnego (Spotify Connect oraz lokalny silnik LibVLC).
/// </summary>
[ApiController]
[Route("api/player")]
[Authorize]
[Produces("application/json")]
public sealed class PlayerController(
    ISpotifyConnectPlaybackService spotify,
    IAudioPlayerService audioPlayer,
    IBreakSchedulerService scheduler,
    IOptions<AudioOptions>? audioOptions = null,
    ILogger<PlayerController>? logger = null,
    IPresentationModeService? presentationMode = null,
    schoolmusicContext? db = null) : ControllerBase
{
    private static readonly string[] SupportedUploadExtensions = [".mp3", ".wav", ".ogg", ".flac", ".m4a", ".mp4"];
    /// <summary>
    /// Pobiera aktualny stan odtwarzacza (tytuł, wykonawca, postęp, głośność, status odtwarzania).
    /// </summary>
    [HttpGet("status")]
    [AllowAnonymous]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
    {
        var localStatus = audioPlayer.GetStatus();
        if (localStatus.Source != "None" || presentationMode?.IsEnabled == true)
            return Ok(localStatus);

        try
        {
            return Ok(await spotify.GetStatusAsync(cancellationToken));
        }
        catch (SpotifyPlaybackException ex)
        {
            return this.Create(ex.StatusCode, ex.Message);
        }
    }

    /// <summary>
    /// Ustawia poziom głośności odtwarzacza (0-100%).
    /// </summary>
    [HttpPost("volume")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SetVolume([FromBody] SetVolumeDto dto, CancellationToken cancellationToken)
    {
        if (audioPlayer.GetStatus().Source != "None" || presentationMode?.IsEnabled == true)
        {
            audioPlayer.SetVolume(dto.Volume);
            return Ok(audioPlayer.GetStatus());
        }

        try
        {
            await spotify.SetVolumeAsync(dto.Volume, cancellationToken);
            return Ok(await spotify.GetStatusAsync(cancellationToken));
        }
        catch (SpotifyPlaybackException ex)
        {
            return this.Create(ex.StatusCode, ex.Message);
        }
    }

    /// <summary>
    /// Zwiększa głośność odtwarzacza o określoną liczbę procent (domyślnie 5%).
    /// </summary>
    [HttpPost("volume/up")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> VolumeUp([FromQuery] int step = 5, CancellationToken cancellationToken = default) =>
        AdjustVolumeAsync(Math.Clamp(step, 0, 100), cancellationToken);

    /// <summary>
    /// Zmniejsza głośność odtwarzacza o określoną liczbę procent (domyślnie 5%).
    /// </summary>
    [HttpPost("volume/down")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> VolumeDown([FromQuery] int step = 5, CancellationToken cancellationToken = default) =>
        AdjustVolumeAsync(-Math.Clamp(step, 0, 100), cancellationToken);

    /// <summary>
    /// Przesyła plik audio (MP3, WAV, OGG, FLAC, M4A, MP4) i natychmiast odtwarza go na radiowęźle.
    /// </summary>
    [HttpPost("upload-and-play")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(100_000_000)]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> UploadAndPlay([FromForm] UploadAndPlayFormDto form, CancellationToken cancellationToken) =>
        HandleUploadedMediaAsync(
            form,
            SupportedUploadExtensions,
            "Unsupported format. Allowed: mp3, wav, ogg, flac, m4a, mp4.",
            cancellationToken);

    /// <summary>
    /// Przesyła plik MP4 i odtwarza go przez LibVLC w dowolnym momencie, z opcją przerwania aktualnie granej muzyki.
    /// </summary>
    [HttpPost("upload-mp4")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(250_000_000)]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> UploadAndPlayMp4([FromForm] UploadAndPlayFormDto form, CancellationToken cancellationToken) =>
        HandleUploadedMediaAsync(
            form,
            [".mp4"],
            "Obsługiwany jest wyłącznie format MP4 (.mp4).",
            cancellationToken);

    /// <summary>
    /// Wstrzymuje aktualne odtwarzanie muzyki.
    /// </summary>
    [HttpPost("pause")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> Pause(CancellationToken cancellationToken) =>
        audioPlayer.GetStatus().Source != "None" || presentationMode?.IsEnabled == true
            ? AudioCommandAsync(audioPlayer.PauseAsync())
            : PlaybackCommandAsync(spotify.PauseAsync(cancellationToken), cancellationToken);

    /// <summary>
    /// Wznawia wstrzymane odtwarzanie muzyki.
    /// </summary>
    [HttpPost("resume")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> Resume(CancellationToken cancellationToken) =>
        audioPlayer.GetStatus().Source != "None" || presentationMode?.IsEnabled == true
            ? AudioCommandAsync(audioPlayer.ResumeAsync())
            : PlaybackCommandAsync(spotify.ResumeAsync(cancellationToken), cancellationToken);

    /// <summary>
    /// Przewija aktualnie odtwarzany utwór w LibVLC do podanej pozycji (w milisekundach).
    /// </summary>
    [HttpPost("seek")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public Task<IActionResult> Seek([FromBody] SeekPlayerDto dto) =>
        AudioCommandAsync(audioPlayer.SeekAsync(dto.PositionMs));

    /// <summary>
    /// Odtwarza utwór z tabeli songs przez lokalny silnik LibVLC.
    /// </summary>
    [HttpPost("play-song/{songId:int}")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> PlaySong(int songId, [FromBody] PlaySongDto? dto = null, CancellationToken cancellationToken = default)
    {
        if (db == null)
        {
            return this.Create(StatusCodes.Status503ServiceUnavailable, "Baza danych utworów jest niedostępna.");
        }

        var song = await db.Songs
            .AsNoTracking()
            .Include(s => s.Artist)
            .FirstOrDefaultAsync(s => s.Id == songId && s.IsActive, cancellationToken);

        if (song == null)
        {
            return this.Create(StatusCodes.Status404NotFound, "Nie znaleziono aktywnego utworu o podanym ID.");
        }

        if (string.IsNullOrWhiteSpace(song.SongUrl))
        {
            return this.Create(StatusCodes.Status400BadRequest, "Ten utwór nie ma przypisanego adresu audio (SongUrl) do odtworzenia przez LibVLC.");
        }

        var options = dto ?? new PlaySongDto();
        return await PlayManualMediaCoreAsync(
            song.SongUrl,
            song.Title,
            song.Artist?.Name ?? "Nieznany wykonawca",
            options.InterruptCurrentPlayback,
            options.ResumeBreakAfterPlayback,
            cancellationToken);
    }

    /// <summary>
    /// Odtwarza wskazany plik lokalny lub strumień z adresu URL.
    /// </summary>
    [HttpPost("play-file")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> PlayFile([FromBody] PlayFileDto dto, CancellationToken cancellationToken) =>
        PlayManualMediaCoreAsync(
            dto.PathOrUrl,
            dto.Title,
            dto.Artist,
            dto.InterruptCurrentPlayback,
            dto.ResumeBreakAfterPlayback,
            cancellationToken);

    /// <summary>
    /// Odtwarza plik MP4 (lokalny lub z linku URL) w dowolnym momencie z opcją przerwania aktualnie granej muzyki.
    /// </summary>
    [HttpPost("play-mp4")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public Task<IActionResult> PlayMp4([FromBody] PlayMp4Dto dto, CancellationToken cancellationToken)
    {
        if (!AudioPlayerService.IsMp4Media(dto.PathOrUrl))
        {
            return Task.FromResult<IActionResult>(this.Create(
                StatusCodes.Status400BadRequest,
                "Ścieżka do pliku lub adres URL musi wskazywać na plik .mp4."));
        }

        return PlayManualMediaCoreAsync(
            dto.PathOrUrl,
            dto.Title,
            dto.Artist,
            dto.InterruptCurrentPlayback,
            dto.ResumeBreakAfterPlayback,
            cancellationToken);
    }

    /// <summary>
    /// Całkowicie zatrzymuje odtwarzanie dźwięku i resetuje stan.
    /// </summary>
    [HttpPost("stop")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Stop(CancellationToken cancellationToken)
    {
        var result = await audioPlayer.StopAsync();
        await scheduler.HandlePlaybackStoppedAsync(cancellationToken);
        if (presentationMode?.IsEnabled != true)
        {
            try
            {
                await spotify.PauseAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException)
            {
                logger?.LogWarning(ex, "Nie udało się wstrzymać Spotify podczas zatrzymywania odtwarzacza.");
            }
        }

        return FromAudioResult(result);
    }

    /// <summary>
    /// Przełącza stan wyciszenia odtwarzacza (Mute/Unmute).
    /// </summary>
    [HttpPost("mute")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<PlayerStatusDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public IActionResult ToggleMute()
    {
        audioPlayer.ToggleMute();
        return Ok(audioPlayer.GetStatus());
    }

    /// <summary>
    /// Pomija bieżący utwór w kolejce radiowęzła i przechodzi do kolejnego.
    /// </summary>
    [HttpPost("skip")]
    [Authorize(Roles = "mod,admin,head_admin")]
    [ProducesResponseType<SkipTrackResponseDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Skip(CancellationToken cancellationToken)
    {
        try
        {
            var skipped = await scheduler.SkipCurrentTrackAsync();
            var status = presentationMode?.IsEnabled == true
                ? audioPlayer.GetStatus()
                : await spotify.GetStatusAsync(cancellationToken);
            return Ok(new SkipTrackResponseDto(skipped, status));
        }
        catch (SpotifyPlaybackException ex)
        {
            return this.Create(ex.StatusCode, ex.Message);
        }
    }

    private async Task<IActionResult> HandleUploadedMediaAsync(
        UploadAndPlayFormDto form,
        IReadOnlyCollection<string> allowedExtensions,
        string invalidFormatMessage,
        CancellationToken cancellationToken)
    {
        var file = form.File;
        if (file == null || file.Length == 0)
            return this.Create(StatusCodes.Status400BadRequest, "No file was uploaded.");

        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!allowedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            return this.Create(StatusCodes.Status400BadRequest, invalidFormatMessage);

        if (!form.InterruptCurrentPlayback && await IsPlaybackCurrentlyActiveAsync(cancellationToken))
        {
            return this.Create(
                StatusCodes.Status409Conflict,
                "Aktualnie trwa odtwarzanie muzyki. Ustaw interruptCurrentPlayback=true, aby je przerwać.");
        }

        var path = await AudioPlayerService.SaveUploadedFileAsync(file, audioOptions?.Value, cancellationToken);

        return await PlayManualMediaCoreAsync(
            path,
            string.IsNullOrWhiteSpace(form.Title) ? Path.GetFileNameWithoutExtension(file.FileName) : form.Title,
            form.Artist ?? "Unknown artist",
            form.InterruptCurrentPlayback,
            form.ResumeBreakAfterPlayback,
            cancellationToken);
    }

    private async Task<IActionResult> PlayManualMediaCoreAsync(
        string pathOrUrl,
        string? title,
        string? artist,
        bool interruptCurrentPlayback,
        bool resumeBreakAfterPlayback,
        CancellationToken cancellationToken)
    {
        if (!interruptCurrentPlayback && await IsPlaybackCurrentlyActiveAsync(cancellationToken))
        {
            return this.Create(
                StatusCodes.Status409Conflict,
                "Aktualnie trwa odtwarzanie muzyki. Ustaw interruptCurrentPlayback=true, aby je przerwać.");
        }

        scheduler.BeginPendingManualPlayback();
        try
        {
            try
            {
                await spotify.PauseAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException)
            {
                logger?.LogWarning(ex, "Nie udało się wstrzymać Spotify przed lokalnym odtwarzaniem.");
            }

            var result = await audioPlayer.PlayFileOrUrlAsync(pathOrUrl, title, artist);
            if (!result.Success)
            {
                scheduler.CancelPendingManualPlayback();
                return FromAudioResult(result);
            }

            await scheduler.CommitManualPlaybackAsync(resumeBreakAfterPlayback, cancellationToken);
            return FromAudioResult(result);
        }
        catch
        {
            scheduler.CancelPendingManualPlayback();
            throw;
        }
    }

    private async Task<bool> IsPlaybackCurrentlyActiveAsync(CancellationToken cancellationToken)
    {
        var local = audioPlayer.GetStatus();
        if (local.Source != "None")
            return true;

        if (presentationMode?.IsEnabled == true)
            return false;

        try
        {
            var spotifyStatus = await spotify.GetStatusAsync(cancellationToken);
            return spotifyStatus.IsPlaying;
        }
        catch (Exception ex) when (ex is SpotifyPlaybackException or HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return false;
        }
    }

    private async Task<IActionResult> AdjustVolumeAsync(int delta, CancellationToken cancellationToken)
    {
        if (audioPlayer.GetStatus().Source != "None" || presentationMode?.IsEnabled == true)
        {
            audioPlayer.SetVolume(audioPlayer.GetVolume() + delta);
            return Ok(audioPlayer.GetStatus());
        }

        try
        {
            var status = await spotify.GetStatusAsync(cancellationToken);
            await spotify.SetVolumeAsync(status.Volume + delta, cancellationToken);
            return Ok(await spotify.GetStatusAsync(cancellationToken));
        }
        catch (SpotifyPlaybackException ex)
        {
            return this.Create(ex.StatusCode, ex.Message);
        }
    }

    private async Task<IActionResult> PlaybackCommandAsync(Task command, CancellationToken cancellationToken)
    {
        try
        {
            await command;
            return Ok(await spotify.GetStatusAsync(cancellationToken));
        }
        catch (SpotifyPlaybackException ex)
        {
            return this.Create(ex.StatusCode, ex.Message);
        }
    }

    private async Task<IActionResult> AudioCommandAsync(Task<ServiceResult<PlayerStatusDto>> command) =>
        FromAudioResult(await command);

    private IActionResult FromAudioResult(ServiceResult<PlayerStatusDto> result) =>
        result.Success
            ? StatusCode(result.StatusCode, result.Data)
            : this.Create(result.StatusCode, result.Message ?? "Błąd odtwarzacza audio.");
}
