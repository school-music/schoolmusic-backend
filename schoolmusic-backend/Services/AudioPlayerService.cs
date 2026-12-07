using LibVLCSharp.Shared;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using schoolmusic_backend.Configuration;
using schoolmusic_backend.Hubs;

namespace schoolmusic_backend.Services
{
    /// <summary>
    /// Reprezentuje aktualny stan odtwarzacza multimediów.
    /// </summary>
    /// <remarks>Wartość Source określa typ źródła; wartości czasowe (CurrentPositionMs, TotalDurationMs) są
    /// podane w milisekundach.</remarks>
    public record PlayerStatusDto(
        bool IsPlaying,
        bool IsPaused,
        int Volume,
        bool IsMuted,
        string Source, // None, LocalAudio, Url, Spotify
        string? Title,
        string? Artist,
        long CurrentPositionMs,
        long TotalDurationMs
    );

    public interface IAudioPlayerService
    {
        int GetVolume();
        void SetVolume(int volume);
        void VolumeUp(int step = 5);
        void VolumeDown(int step = 5);
        void ToggleMute();
        void SetMute(bool mute);

        PlayerStatusDto GetStatus();
        Task<ServiceResult<PlayerStatusDto>> PlayFileOrUrlAsync(string pathOrUrl, string? title = null, string? artist = null);
        Task<ServiceResult<PlayerStatusDto>> PauseAsync();
        Task<ServiceResult<PlayerStatusDto>> ResumeAsync();
        Task<ServiceResult<PlayerStatusDto>> StopAsync();
        Task<ServiceResult<PlayerStatusDto>> SeekAsync(long positionMs);

        /// <summary>
        /// Zdarzenie wywoływane po zakończeniu odtwarzania utworu
        /// </summary>
        event Action? MediaEnded;
    }

    /// <summary>
    /// Udostępnia odtwarzanie audio przy użyciu LibVLC; zarządza głośnością, kontrolą odtwarzania i rozsyłaniem statusu
    /// do klientów SignalR.
    /// </summary>
    public class AudioPlayerService : IAudioPlayerService, IDisposable
    {
        private static readonly Lock CoreInitLock = new();
        private static bool _coreInitialized;
        private static readonly HttpClient SharedHttpClient = CreateSharedHttpClient();

        private static HttpClient CreateSharedHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("SchoolMusic/1.0");
            return client;
        }
        private static readonly HashSet<string> SupportedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".mp4", ".m4a", ".wav", ".ogg", ".flac", ".aac", ".webm", ".mkv"
        };

        private readonly LibVLCSharp.Shared.LibVLC _libVLC;
        private readonly MediaPlayer _mediaPlayer;
        private readonly IHubContext<QueueHub> _hubContext;
        private readonly ILogger<AudioPlayerService> _logger;
        private readonly object _lock = new();

        private long _playbackGeneration;
        private string _currentSource = "None";
        private string? _currentTitle;
        private string? _currentArtist;
        private string? _activeTempCacheFile;

        public event Action? MediaEnded;

        public AudioPlayerService(
            IHubContext<QueueHub> hubContext,
            ILogger<AudioPlayerService> logger,
            IOptions<AudioOptions>? audioOptions = null)
        {
            _hubContext = hubContext;
            _logger = logger;

            EnsureLibVlcInitialized();

            string[] vlcOptions = BuildVlcOptions(audioOptions?.Value, OperatingSystem.IsWindows());

            _libVLC = new LibVLCSharp.Shared.LibVLC(enableDebugLogs: false, vlcOptions);
            _mediaPlayer = new MediaPlayer(_libVLC)
            {
                Volume = 50 // Domyślna głośność 50%
            };

            // Eventy LibVLC
            _mediaPlayer.EndReached += (s, e) =>
            {
                var generation = Interlocked.Read(ref _playbackGeneration);
                Task.Run(async () =>
                {
                    try
                    {
                        lock (_lock)
                        {
                            if (generation != Interlocked.Read(ref _playbackGeneration))
                            {
                                return;
                            }

                            _currentSource = "None";
                            _currentTitle = null;
                            _currentArtist = null;
                            CleanupTempCacheFileLocked();
                        }
                        await BroadcastPlaybackStatusAsync();
                        MediaEnded?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Błąd podczas obsługi zakończenia lokalnego odtwarzania.");
                    }
                });
            };

            _mediaPlayer.EncounteredError += (s, e) =>
            {
                var generation = Interlocked.Read(ref _playbackGeneration);
                Task.Run(async () =>
                {
                    try
                    {
                        lock (_lock)
                        {
                            if (generation != Interlocked.Read(ref _playbackGeneration))
                            {
                                return;
                            }

                            _currentSource = "None";
                            _currentTitle = null;
                            _currentArtist = null;
                            CleanupTempCacheFileLocked();
                        }
                        _logger.LogError("LibVLC zgłosił błąd lokalnego odtwarzania.");
                        await BroadcastPlaybackStatusAsync();
                        MediaEnded?.Invoke();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Błąd podczas obsługi awarii lokalnego odtwarzania.");
                    }
                });
            };
        }

        // głośność

        /// <summary>
        /// Zwraca aktualną głośność
        /// </summary>
        public int GetVolume()
        {
            lock (_lock)
            {
                return _mediaPlayer.Volume;
            }
        }

        /// <summary>
        /// Ustawia głośność na podaną
        /// </summary>
        /// <param name="volume">Oczekiwana głośność</param>
        public void SetVolume(int volume)
        {
            lock (_lock)
            {
                int clamped = Math.Clamp(volume, 0, 150);
                _mediaPlayer.Volume = clamped;
                if (clamped > 0 && _mediaPlayer.Mute)
                {
                    _mediaPlayer.Mute = false;
                }
            }
            _ = BroadcastVolumeStatusAsync();
        }

        /// <summary>
        /// Dwie funkcje które mają na celu zwiększenie/zmiejszenie głośności,
        /// tak jak guziki na telefonie, domyślnie o 5
        /// </summary>
        public void VolumeUp(int step = 5) => SetVolume(_mediaPlayer.Volume + step);
        public void VolumeDown(int step = 5) => SetVolume(_mediaPlayer.Volume - step);

        /// <summary>
        /// Wycisza lub odcisza głośnik w zależności od wcześniejszego
        /// stanu wyciszenia
        /// </summary>
        public void ToggleMute()
        {
            lock (_lock)
            {
                _mediaPlayer.Mute = !_mediaPlayer.Mute;
            }
            _ = BroadcastVolumeStatusAsync();
        }

        /// <summary>
        /// Ustawia stan wyciszenia odtwarzacza multimedialnego.
        /// </summary>
        /// <remarks>Operacja jest synchronizowana przez blok lock dla bezpieczeństwa wątków. Zmiana stanu
        /// jest rozgłaszana asynchronicznie przez BroadcastVolumeStatusAsync.</remarks>
        public void SetMute(bool mute)
        {
            lock (_lock)
            {
                _mediaPlayer.Mute = mute;
            }
            _ = BroadcastVolumeStatusAsync();
        }

        // odtwarzanie

        /// <summary>
        /// Aktualny status odtwarzania
        /// </summary>
        /// <returns>Kiedyś to napisze</returns>
        public PlayerStatusDto GetStatus()
        {
            lock (_lock)
            {
                bool isPlaying = _mediaPlayer.IsPlaying;
                bool isPaused = _mediaPlayer.State == VLCState.Paused;
                long time = _mediaPlayer.Time;
                long length = _mediaPlayer.Length;

                return new PlayerStatusDto(
                    IsPlaying: isPlaying,
                    IsPaused: isPaused,
                    Volume: _mediaPlayer.Volume,
                    IsMuted: _mediaPlayer.Mute,
                    Source: _currentSource,
                    Title: _currentTitle,
                    Artist: _currentArtist,
                    CurrentPositionMs: time > 0 ? time : 0,
                    TotalDurationMs: length > 0 ? length : 0
                );
            }
        }

        /// <summary>
        /// Odtwarza podany link lub plik
        /// </summary>
        /// <param name="pathOrUrl">Link lub ścieżka do pliku docelowego</param>
        /// <param name="title">Tytuł utworu</param>
        /// <param name="artist">Nazwa wykonwacy</param>
        public async Task<ServiceResult<PlayerStatusDto>> PlayFileOrUrlAsync(string pathOrUrl, string? title = null, string? artist = null)
        {
            if (string.IsNullOrWhiteSpace(pathOrUrl))
            {
                return ServiceResult<PlayerStatusDto>.BadRequest("Ścieżka do pliku lub adres URL nie mogą być puste.");
            }

            string? newTempCacheFile = null;
            try
            {
                Media media;
                string source;

                if (Uri.TryCreate(pathOrUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    // Bezpieczne pobranie strumienia do unikalnego pliku tymczasowego na dysku
                    // Rozwiązuje błędy 'cache_read stream error: cannot pre fill buffer' i demux w LibVLC
                    newTempCacheFile = await DownloadStreamToTempFileAsync(uri);

                    media = new Media(_libVLC, newTempCacheFile, FromType.FromPath);
                    source = "Url";
                    title ??= Path.GetFileNameWithoutExtension(uri.LocalPath);
                }
                else if (File.Exists(pathOrUrl))
                {
                    media = new Media(_libVLC, pathOrUrl, FromType.FromPath);
                    source = "LocalAudio";
                    title ??= Path.GetFileNameWithoutExtension(pathOrUrl);
                }
                else
                {
                    return ServiceResult<PlayerStatusDto>.NotFound($"Nie znaleziono pliku: '{pathOrUrl}' ani nie jest to poprawny URL HTTP/HTTPS.");
                }

                lock (_lock)
                {
                    Interlocked.Increment(ref _playbackGeneration);
                    _mediaPlayer.Stop();
                    CleanupTempCacheFileLocked();
                    _activeTempCacheFile = newTempCacheFile;
                    newTempCacheFile = null;
                    _currentSource = source;
                    _currentTitle = string.IsNullOrWhiteSpace(title) ? "Nagranie radiowęzła" : title;
                    _currentArtist = string.IsNullOrWhiteSpace(artist) ? "Szkolny radiowęzeł" : artist;
                    _mediaPlayer.Play(media);
                }

                await BroadcastPlaybackStatusAsync();
                _logger.LogInformation(
                    "Rozpoczęto lokalne odtwarzanie ze źródła {Source}.",
                    source);

                return ServiceResult<PlayerStatusDto>.Ok(GetStatus(), "Rozpoczęto odtwarzanie.");
            }
            catch (HttpRequestException ex)
            {
                TryDeleteTempFile(newTempCacheFile);
                _logger.LogError(ex, "Nie udało się pobrać pliku ze źródła ({StatusCode}).", ex.StatusCode);
                var statusLabel = ex.StatusCode.HasValue ? $" (HTTP {(int)ex.StatusCode.Value})" : "";
                return ServiceResult<PlayerStatusDto>.BadRequest($"Nie udało się pobrać pliku ze źródła{statusLabel}.");
            }
            catch (Exception ex)
            {
                TryDeleteTempFile(newTempCacheFile);
                _logger.LogError(ex, "Nie udało się uruchomić lokalnego odtwarzania.");
                return ServiceResult<PlayerStatusDto>.BadRequest("Nie udało się uruchomić lokalnego odtwarzania.");
            }
        }

        /// <summary>
        /// Zatrzymuje odtwarzanie
        /// </summary>
        public async Task<ServiceResult<PlayerStatusDto>> PauseAsync()
        {
            lock (_lock)
            {
                if (!_mediaPlayer.IsPlaying && _mediaPlayer.State != VLCState.Buffering)
                {
                    return ServiceResult<PlayerStatusDto>.BadRequest("Odtwarzacz nie odtwarza obecnie żadnego utworu.");
                }
                _mediaPlayer.SetPause(true);
            }

            await BroadcastPlaybackStatusAsync();
            return ServiceResult<PlayerStatusDto>.Ok(GetStatus(), "Odtwarzanie wstrzymane.");
        }

        /// <summary>
        /// Wznawia odtwarzanie
        /// </summary>
        public async Task<ServiceResult<PlayerStatusDto>> ResumeAsync()
        {
            lock (_lock)
            {
                if (_mediaPlayer.State != VLCState.Paused)
                {
                    return ServiceResult<PlayerStatusDto>.BadRequest("Odtwarzacz nie jest obecnie wstrzymany.");
                }
                _mediaPlayer.SetPause(false);
            }

            await BroadcastPlaybackStatusAsync();
            return ServiceResult<PlayerStatusDto>.Ok(GetStatus(), "Wznowiono odtwarzanie.");
        }

        /// <summary>
        /// Zatrzymuje odtwarzanie, resetuje informacje o aktualnym źródle i metadanych utworu
        /// oraz rozsyła zaktualizowany stan odtwarzacza.
        /// </summary>
        public async Task<ServiceResult<PlayerStatusDto>> StopAsync()
        {
            lock (_lock)
            {
                Interlocked.Increment(ref _playbackGeneration);
                _mediaPlayer.Stop();
                CleanupTempCacheFileLocked();
                _currentSource = "None";
                _currentTitle = null;
                _currentArtist = null;
            }

            await BroadcastPlaybackStatusAsync();
            return ServiceResult<PlayerStatusDto>.Ok(GetStatus(), "Zatrzymano odtwarzanie.");
        }

        /// <summary>
        /// Przewija aktualnie odtwarzany utwór do wskazanej pozycji w milisekundach.
        /// </summary>
        public async Task<ServiceResult<PlayerStatusDto>> SeekAsync(long positionMs)
        {
            lock (_lock)
            {
                if (_currentSource == "None" || (!_mediaPlayer.IsPlaying && _mediaPlayer.State != VLCState.Paused))
                {
                    return ServiceResult<PlayerStatusDto>.BadRequest("Odtwarzacz nie odtwarza obecnie żadnego utworu.");
                }

                long length = _mediaPlayer.Length;
                long clamped = length > 0
                    ? Math.Clamp(positionMs, 0, length)
                    : Math.Max(0, positionMs);
                _mediaPlayer.Time = clamped;
            }

            await BroadcastPlaybackStatusAsync();
            return ServiceResult<PlayerStatusDto>.Ok(GetStatus(), "Zmieniono pozycję odtwarzania.");
        }

        public static string ResolveRecordingsDirectory(AudioOptions? options) =>
            string.IsNullOrWhiteSpace(options?.RecordingsDirectory)
                ? Path.Combine(AppContext.BaseDirectory, "recordings")
                : options.RecordingsDirectory;

        public static async Task<string> SaveUploadedFileAsync(
            IFormFile file,
            AudioOptions? options,
            CancellationToken cancellationToken)
        {
            var directory = ResolveRecordingsDirectory(options);
            Directory.CreateDirectory(directory);
            var safeFileName = Path.GetFileName(file.FileName);
            var path = Path.Combine(directory, $"{Guid.NewGuid()}_{safeFileName}");
            await using var stream = File.Create(path);
            await file.CopyToAsync(stream, cancellationToken);
            return path;
        }

        public static bool IsMp4Media(string? pathOrUrl)
        {
            if (string.IsNullOrWhiteSpace(pathOrUrl))
            {
                return false;
            }

            if (Uri.TryCreate(pathOrUrl.Trim(), UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return string.Equals(Path.GetExtension(uri.AbsolutePath), ".mp4", StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(Path.GetExtension(pathOrUrl.Trim()), ".mp4", StringComparison.OrdinalIgnoreCase);
        }

        public static string ResolveTempDownloadExtension(Uri uri, string? contentType)
        {
            var ext = Path.GetExtension(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(ext) && SupportedMediaExtensions.Contains(ext))
            {
                return ext.ToLowerInvariant();
            }

            return contentType?.ToLowerInvariant() switch
            {
                "video/mp4" => ".mp4",
                "audio/mp4" or "audio/x-m4a" => ".m4a",
                "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
                "audio/ogg" or "application/ogg" => ".ogg",
                "audio/flac" or "audio/x-flac" => ".flac",
                "video/webm" or "audio/webm" => ".webm",
                _ => ".mp3"
            };
        }

        private static async Task<string> DownloadStreamToTempFileAsync(Uri uri)
        {
            using var response = await SharedHttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            var ext = ResolveTempDownloadExtension(uri, response.Content.Headers.ContentType?.MediaType);
            var tempFile = Path.Combine(Path.GetTempPath(), $"schoolmusic_stream_{Guid.NewGuid():N}{ext}");

            await using (var remoteStream = await response.Content.ReadAsStreamAsync())
            await using (var fileStream = File.Create(tempFile))
            {
                await remoteStream.CopyToAsync(fileStream);
            }

            return tempFile;
        }

        // websockety - SignalR

        /// <summary>
        /// Wysyła do wszystkich klientów SignalR komunikat o zmianie głośności
        /// zawierający aktualne wartości głośności i stanu wyciszenia.
        /// </summary>
        private async Task BroadcastVolumeStatusAsync()
        {
            await _hubContext.Clients.All.SendAsync("VolumeChanged", new
            {
                volume = _mediaPlayer.Volume,
                isMuted = _mediaPlayer.Mute
            });
        }

        /// <summary>
        /// Wysyła do wsyztskich klientów SignalR komunikat o zmianie odtwarzania
        /// </summary>
        private async Task BroadcastPlaybackStatusAsync()
        {
            var status = GetStatus();
            await _hubContext.Clients.All.SendAsync("PlaybackStatusChanged", status);
            await _hubContext.Clients.Group(QueueHub.KioskGroup).SendAsync("NowPlayingChanged", status);
        }

        /// <summary>
        /// Buduje listę argumentów wiersza poleceń dla instancji LibVLC z uwzględnieniem systemu operacyjnego.
        /// </summary>
        public static string[] BuildVlcOptions(AudioOptions? options, bool isWindows)
        {
            var args = new List<string>
            {
                "--file-caching=2000",
                "--network-caching=2000",
                "--clock-jitter=0"
            };

            var output = options?.LibVlcOutput?.Trim();
            if (!string.IsNullOrWhiteSpace(output))
            {
                args.Add($"--aout={output}");
            }
            else if (isWindows)
            {
                args.Add("--aout=directsound");
            }

            if (options?.ExtraVlcOptions != null)
            {
                foreach (var extra in options.ExtraVlcOptions)
                {
                    if (!string.IsNullOrWhiteSpace(extra))
                    {
                        args.Add(extra.Trim());
                    }
                }
            }

            return args.ToArray();
        }

        private static void EnsureLibVlcInitialized()
        {
            lock (CoreInitLock)
            {
                if (_coreInitialized)
                {
                    return;
                }

                LibVLCSharp.Shared.Core.Initialize();
                _coreInitialized = true;
            }
        }

        private void CleanupTempCacheFileLocked()
        {
            TryDeleteTempFile(_activeTempCacheFile);
            _activeTempCacheFile = null;
        }

        private static void TryDeleteTempFile(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Ignoruj błędy sprzątania plików tymczasowych (np. blokada podczas zamykania uchwytu).
            }
        }

        /// <summary>
        /// Zwalnia zasoby zarządzane używane przez AudioPlayerService
        /// </summary>
        public void Dispose()
        {
            lock (_lock)
            {
                _mediaPlayer?.Stop();
                CleanupTempCacheFileLocked();
            }
            _mediaPlayer?.Dispose();
            _libVLC?.Dispose();
        }
    }
}
