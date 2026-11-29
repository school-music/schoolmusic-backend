using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using schoolmusic_backend.Configuration;
using schoolmusic_backend.Controllers;
using schoolmusic_backend.Hubs;
using schoolmusic_backend.Models;
using schoolmusic_backend.Services;
using StackExchange.Redis;

namespace schoolmusic_backend.Tests;

public sealed class PresentationModeTests
{
    private static async Task<string> LoginAsAsync(HttpClient client, string username, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/auth/login", new { name = username, password });
        resp.EnsureSuccessStatusCode();
        var dto = await resp.Content.ReadFromJsonAsync<UsersController.LoginResponseDto>();
        Assert.NotNull(dto);
        return dto.jwtSecurityToken;
    }

    private sealed class SchedulerFixture : IAsyncDisposable
    {
        public ServiceProvider Provider { get; }
        public BreakSchedulerService Service { get; }
        public Mock<ISpotifyConnectPlaybackService> Spotify { get; } = new();
        public Mock<IAudioPlayerService> AudioPlayer { get; } = new();
        public PresentationModeService PresentationMode { get; }
        public AdjustableTimeProvider Clock { get; }

        public PlayerStatusDto CurrentPlayerStatus { get; set; } =
            new(false, false, 50, false, "None", null, null, 0, 0);

        public SchedulerFixture(DateTime initialLocalTime)
        {
            Clock = new AdjustableTimeProvider();
            Clock.SetLocalTime(initialLocalTime);
            PresentationMode = new PresentationModeService(Options.Create(new PresentationOptions
            {
                Enabled = true,
                DatabaseOnlyTracks = true,
                CloseVotingOnBreakStart = true,
                IgnoreSongCooldown = true
            }));

            var services = new ServiceCollection();
            var dbName = $"PresentationScheduler_{Guid.NewGuid():N}";
            services.AddDbContext<schoolmusicContext>(options => options.UseInMemoryDatabase(dbName));
            services.AddMemoryCache();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IPresentationModeService>(PresentationMode);
            services.AddSingleton(AudioPlayer.Object);
            services.AddSingleton(Spotify.Object);
            services.AddScoped<IBreakService, BreakService>();
            services.AddScoped<IVotingTargetService, VotingTargetService>();
            services.AddScoped<ISystemStatusService, SystemStatusService>();
            services.AddScoped<ISongSourceService>(_ => Mock.Of<ISongSourceService>());

            var hubClient = new Mock<IClientProxy>();
            hubClient.Setup(c => c.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var hubClients = new Mock<IHubClients>();
            hubClients.Setup(c => c.Group(It.IsAny<string>())).Returns(hubClient.Object);
            hubClients.Setup(c => c.All).Returns(hubClient.Object);
            var hubContext = new Mock<IHubContext<QueueHub>>();
            hubContext.Setup(c => c.Clients).Returns(hubClients.Object);
            services.AddSingleton(hubContext.Object);

            var redisDb = new Mock<IDatabase>();
            redisDb.Setup(d => d.ListRangeAsync(It.IsAny<RedisKey>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CommandFlags>()))
                .ReturnsAsync([]);
            var redis = new Mock<IConnectionMultiplexer>();
            redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object?>())).Returns(redisDb.Object);
            services.AddSingleton(redis.Object);
            services.AddScoped<IQueueService, QueueService>();

            AudioPlayer.Setup(a => a.GetStatus()).Returns(() => CurrentPlayerStatus);
            AudioPlayer.Setup(a => a.PlayFileOrUrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
                .ReturnsAsync((string pathOrUrl, string? title, string? artist) =>
                {
                    CurrentPlayerStatus = new PlayerStatusDto(true, false, 50, false, "Url", title, artist, 0, 120_000);
                    return ServiceResult<PlayerStatusDto>.Ok(CurrentPlayerStatus, "Rozpoczęto odtwarzanie.");
                });
            AudioPlayer.Setup(a => a.StopAsync())
                .ReturnsAsync(() =>
                {
                    CurrentPlayerStatus = new PlayerStatusDto(false, false, 50, false, "None", null, null, 0, 0);
                    return ServiceResult<PlayerStatusDto>.Ok(CurrentPlayerStatus, "Zatrzymano.");
                });

            Provider = services.BuildServiceProvider();
            Service = new BreakSchedulerService(
                Provider.GetRequiredService<IServiceScopeFactory>(),
                AudioPlayer.Object,
                hubContext.Object,
                NullLogger<BreakSchedulerService>.Instance,
                Clock,
                PresentationMode);
        }

        public async Task TickAsync()
        {
            var tick = typeof(BreakSchedulerService).GetMethod("TickAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)tick.Invoke(Service, [CancellationToken.None])!;
        }

        public async ValueTask DisposeAsync()
        {
            Service.Dispose();
            await Provider.DisposeAsync();
        }
    }

    [Fact]
    public async Task PresentationScheduler_PlaysVotedDatabaseTracksSequentiallyViaLibVlcWithoutSpotify()
    {
        var startLocal = new DateTime(2026, 11, 29, 12, 0, 0); // Niedziela
        await using var fixture = new SchedulerFixture(startLocal.AddMinutes(-2));

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
            var artist = new Artist { Id = 1, Name = "Demo Band", Source = "other" };
            var breakEntity = new Break
            {
                Id = 1,
                BreakDate = DateOnly.FromDateTime(startLocal),
                BreakNumber = 1,
                StartAt = startLocal,
                EndsAt = startLocal.AddMinutes(15),
                VoteEnds = startLocal,
                MusicEnabled = true
            };
            var songA = new Song { Id = 10, Title = "Second Winner", ArtistId = 1, Artist = artist, Source = "other", SongUrl = "https://cdn.example/b.mp3", DurationMs = 60_000, IsActive = true };
            var songB = new Song { Id = 11, Title = "Top Voted", ArtistId = 1, Artist = artist, Source = "other", SongUrl = "https://cdn.example/a.mp3", DurationMs = 60_000, IsActive = true };
            var songNoUrl = new Song { Id = 12, Title = "Missing Link", ArtistId = 1, Artist = artist, Source = "spotify", SpotifyId = "0DiWol3AO6WpXZgp0goxAV", SongUrl = null, DurationMs = 60_000, IsActive = true };

            var q1 = new QueueItem { Id = 101, BreakId = 1, Break = breakEntity, SongId = 10, Song = songA, Status = QueueItemStatuses.Queued, ModerationStatus = "approved", OrderIndex = 1 };
            var q2 = new QueueItem { Id = 102, BreakId = 1, Break = breakEntity, SongId = 11, Song = songB, Status = QueueItemStatuses.Queued, ModerationStatus = "approved", OrderIndex = 2 };
            var q3 = new QueueItem { Id = 103, BreakId = 1, Break = breakEntity, SongId = 12, Song = songNoUrl, Status = QueueItemStatuses.Queued, ModerationStatus = "approved", OrderIndex = 3 };

            db.Artists.Add(artist);
            db.Breaks.Add(breakEntity);
            db.Songs.AddRange(songA, songB, songNoUrl);
            db.QueueItems.AddRange(q1, q2, q3);
            db.Votes.AddRange(
                new Vote { UserId = 1, QueueItemId = 102 },
                new Vote { UserId = 2, QueueItemId = 102 },
                new Vote { UserId = 1, QueueItemId = 101 });
            await db.SaveChangesAsync();
        }

        // Przed przerwą nic nie gra
        await fixture.TickAsync();
        fixture.AudioPlayer.Verify(a => a.PlayFileOrUrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);

        // Start przerwy -> startuje Top Voted (2 głosy), brak linku jest skipped, Spotify nie jest wywoływany
        fixture.Clock.SetLocalTime(startLocal.AddSeconds(5));
        await fixture.TickAsync();

        fixture.AudioPlayer.Verify(a => a.PlayFileOrUrlAsync("https://cdn.example/a.mp3", "Top Voted", "Demo Band"), Times.Once);
        fixture.Spotify.Verify(s => s.StartPlaybackAsync(It.IsAny<IReadOnlyList<SpotifyQueueTrack>>(), It.IsAny<CancellationToken>()), Times.Never);

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
            Assert.Equal(QueueItemStatuses.Playing, (await db.QueueItems.FindAsync(102))!.Status);
            Assert.Equal(QueueItemStatuses.Skipped, (await db.QueueItems.FindAsync(103))!.Status);
            Assert.Equal(102, (await db.PlaybackStates.FindAsync((sbyte)1))!.CurrentQueueItemId);
        }

        // Koniec pierwszego utworu -> automatycznie rusza Second Winner (1 głos)
        fixture.CurrentPlayerStatus = new PlayerStatusDto(false, false, 50, false, "None", null, null, 0, 0);
        await fixture.TickAsync();

        fixture.AudioPlayer.Verify(a => a.PlayFileOrUrlAsync("https://cdn.example/b.mp3", "Second Winner", "Demo Band"), Times.Once);
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
            Assert.Equal(QueueItemStatuses.Played, (await db.QueueItems.FindAsync(102))!.Status);
            Assert.Equal(QueueItemStatuses.Playing, (await db.QueueItems.FindAsync(101))!.Status);
        }

        // Koniec przerwy -> zatrzymuje LibVLC i archiwizuje przerwę
        fixture.Clock.SetLocalTime(startLocal.AddMinutes(16));
        await fixture.TickAsync();

        fixture.AudioPlayer.Verify(a => a.StopAsync(), Times.Once);
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
            Assert.Empty(await db.QueueItems.ToListAsync());
            Assert.Equal(2, await db.Histories.CountAsync());
        }
    }

    [Fact]
    public async Task PresentationScheduler_Mp4Interruption_SupportsHaltingOrResumingBreakQueue()
    {
        var startLocal = new DateTime(2026, 11, 29, 14, 0, 0);
        await using var fixture = new SchedulerFixture(startLocal.AddSeconds(5));

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
            var artist = new Artist { Id = 1, Name = "Artist", Source = "other" };
            var brk = new Break { Id = 1, BreakDate = DateOnly.FromDateTime(startLocal), BreakNumber = 1, StartAt = startLocal, EndsAt = startLocal.AddMinutes(20), VoteEnds = startLocal, MusicEnabled = true };
            var s1 = new Song { Id = 1, Title = "Track 1", ArtistId = 1, Artist = artist, Source = "other", SongUrl = "https://cdn.example/1.mp3", DurationMs = 120_000, IsActive = true };
            var s2 = new Song { Id = 2, Title = "Track 2", ArtistId = 1, Artist = artist, Source = "other", SongUrl = "https://cdn.example/2.mp3", DurationMs = 120_000, IsActive = true };
            db.Artists.Add(artist);
            db.Breaks.Add(brk);
            db.Songs.AddRange(s1, s2);
            db.QueueItems.AddRange(
                new QueueItem { Id = 1, BreakId = 1, Break = brk, SongId = 1, Song = s1, Status = QueueItemStatuses.Queued, ModerationStatus = "approved", OrderIndex = 1 },
                new QueueItem { Id = 2, BreakId = 1, Break = brk, SongId = 2, Song = s2, Status = QueueItemStatuses.Queued, ModerationStatus = "approved", OrderIndex = 2 });
            await db.SaveChangesAsync();
        }

        // Startuje Track 1
        await fixture.TickAsync();
        Assert.Equal("Track 1", fixture.CurrentPlayerStatus.Title);

        // Przerwanie przez MP4 z resumeBreakAfterPlayback = true
        fixture.Service.BeginPendingManualPlayback();
        await fixture.AudioPlayer.Object.PlayFileOrUrlAsync("C:\\media\\promo.mp4", "Promo MP4", "Szkoła");
        await fixture.Service.CommitManualPlaybackAsync(resumeBreakAfterPlayback: true);

        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
            Assert.Equal(QueueItemStatuses.Skipped, (await db.QueueItems.FindAsync(1))!.Status);
            Assert.Null((await db.PlaybackStates.FindAsync((sbyte)1))!.CurrentQueueItemId);
        }

        // Podczas trwania MP4 scheduler nie nadpisuje odtwarzania Track 2
        await fixture.TickAsync();
        fixture.AudioPlayer.Verify(a => a.PlayFileOrUrlAsync("https://cdn.example/2.mp3", It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);

        // Gdy MP4 się kończy -> przy resume=true wznawia kolejkę od Track 2
        fixture.CurrentPlayerStatus = new PlayerStatusDto(false, false, 50, false, "None", null, null, 0, 0);
        await fixture.TickAsync();
        fixture.AudioPlayer.Verify(a => a.PlayFileOrUrlAsync("https://cdn.example/2.mp3", "Track 2", "Artist"), Times.Once);

        // Drugie przerwanie przez MP4 z resumeBreakAfterPlayback = false -> zatrzymuje muzykę na resztę przerwy
        fixture.Service.BeginPendingManualPlayback();
        await fixture.AudioPlayer.Object.PlayFileOrUrlAsync("C:\\media\\announcement.mp4", "Announcement", "Dyrekcja");
        await fixture.Service.CommitManualPlaybackAsync(resumeBreakAfterPlayback: false);

        fixture.CurrentPlayerStatus = new PlayerStatusDto(false, false, 50, false, "None", null, null, 0, 0);
        await fixture.TickAsync();
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
            Assert.Equal(QueueItemStatuses.Skipped, (await db.QueueItems.FindAsync(2))!.Status);
        }
    }

    [Fact]
    public async Task PresentationMode_EnforcesDatabaseOnlyVotingAndClosesOnBreakStart()
    {
        using var factory = new TestWebApplicationFactory
        {
            ExtraConfiguration = new Dictionary<string, string?>
            {
                ["Presentation:Enabled"] = "true",
                ["Presentation:DatabaseOnlyTracks"] = "true",
                ["Presentation:CloseVotingOnBreakStart"] = "true",
                ["Presentation:IgnoreSongCooldown"] = "true",
                ["Voting:AllowVotingOutsideSchedule"] = "true"
            }
        };

        var admin = await factory.SeedUserAsync("pres_admin", "AdminPass123!", rankId: 3);
        var student = await factory.SeedUserAsync("pres_student", "StudentPass123!", rankId: 1);

        // Dopasowujemy przerwę do bieżącego zegara UTC/Europe/Warsaw, żeby token JWT pozostawał ważny
        var localNow = factory.TimeProviderInstance.GetLocalNow().DateTime;
        var startLocal = localNow.AddMinutes(10);

        int playableSongId;
        int noUrlSongId;
        int breakId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<schoolmusicContext>();
            var artist = new Artist { Name = "DB Artist", Source = "other" };
            var playableSong = new Song { Title = "DB Playable", Artist = artist, Source = "other", SongUrl = "https://cdn.example/playable.mp3", DurationMs = 150_000, IsActive = true };
            var noUrlSong = new Song { Title = "DB NoUrl", Artist = artist, Source = "spotify", SpotifyId = "0DiWol3AO6WpXZgp0goxAV", SongUrl = null, DurationMs = 150_000, IsActive = true };
            var brk = new Break
            {
                BreakDate = DateOnly.FromDateTime(startLocal),
                BreakNumber = 1,
                StartAt = startLocal,
                EndsAt = startLocal.AddMinutes(10),
                VoteEnds = startLocal,
                MusicEnabled = true
            };
            db.Artists.Add(artist);
            db.Songs.AddRange(playableSong, noUrlSong);
            db.Breaks.Add(brk);
            await db.SaveChangesAsync();

            // Utwór grany przed chwilą (normalnie 24h cooldown) — w trybie prezentacji ma być dalej dostępny
            db.Histories.Add(new History
            {
                SongId = playableSong.Id,
                BreakId = brk.Id,
                PlayedAt = factory.TimeProviderInstance.GetUtcNow().UtcDateTime.AddMinutes(-5),
                Votes = 3
            });
            await db.SaveChangesAsync();

            playableSongId = playableSong.Id;
            noUrlSongId = noUrlSong.Id;
            breakId = brk.Id;
        }

        using var studentClient = factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await LoginAsAsync(studentClient, student.UserLogin, "StudentPass123!"));

        using var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await LoginAsAsync(adminClient, admin.UserLogin, "AdminPass123!"));

        // 1. Zewnętrzne wyszukiwanie Spotify wyłączone (503)
        var searchResp = await studentClient.GetAsync("/api/tracks/search?q=Daft");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, searchResp.StatusCode);
        factory.SongSourceMock.Verify(s => s.SearchTracksAsync(It.IsAny<string>()), Times.Never);

        // 2. Katalog /api/tracks zwraca wyłącznie utwory z bazy z SongUrl
        var tracksResp = await studentClient.GetFromJsonAsync<TracksPagedResponseDto>("/api/tracks");
        Assert.NotNull(tracksResp);
        var onlyTrack = Assert.Single(tracksResp.Items);
        Assert.Equal(playableSongId, onlyTrack.Id);

        // 3. Zgłoszenie utworu ze Spotify lub bez linku zostaje odrzucone (400)
        var spotifyPropose = await studentClient.PostAsJsonAsync("/api/queue/propose", new { spotifyId = "69kOkLUCkxIZYexIgSG8rq", breakId });
        Assert.Equal(HttpStatusCode.BadRequest, spotifyPropose.StatusCode);

        var noUrlPropose = await studentClient.PostAsJsonAsync("/api/queue/propose", new { songId = noUrlSongId, breakId });
        Assert.Equal(HttpStatusCode.BadRequest, noUrlPropose.StatusCode);

        // 4. Zgłoszenie utworu z bazy z linkiem przechodzi od razu jako approved (mimo braku greenlisty i mimo historii)
        var proposeResp = await studentClient.PostAsJsonAsync("/api/queue/propose", new { songId = playableSongId, breakId });
        Assert.Equal(HttpStatusCode.Created, proposeResp.StatusCode);
        var proposed = await proposeResp.Content.ReadFromJsonAsync<ProposeSongApprovedDto>();
        Assert.Equal("approved", proposed!.Status);
        Assert.Equal(1, proposed.VotesCount);

        // 5. Gdy przerwa się rozpoczyna -> głosowanie się zamyka (po głosowaniu)
        factory.TimeProviderInstance.SetLocalTime(startLocal.AddSeconds(1));
        var target = await studentClient.GetFromJsonAsync<VotingTargetDto>("/api/queue/voting-target");
        Assert.False(target!.IsOpen);
        Assert.Equal("voting_cutoff_passed", target.ReasonCode);

        var lateVote = await adminClient.PostAsJsonAsync("/api/queue/vote", new { queueItemId = proposed.QueueItemId });
        Assert.Equal(HttpStatusCode.BadRequest, lateVote.StatusCode);

        // 6. Realny DI z Program.cs: ProcessTickAsync na schedulerze z kontenera DI puszcza utwór z DB przez LibVLC (IAudioPlayerService)
        factory.AudioPlayerMock
            .Setup(a => a.PlayFileOrUrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(ServiceResult<PlayerStatusDto>.Ok(
                new PlayerStatusDto(true, false, 50, false, "Url", "DB Playable", "DB Artist", 0, 150_000)));
        var diScheduler = factory.Services.GetRequiredService<IBreakSchedulerService>();
        await diScheduler.ProcessTickAsync();
        factory.AudioPlayerMock.Verify(
            a => a.PlayFileOrUrlAsync("https://cdn.example/playable.mp3", "DB Playable", "DB Artist"),
            Times.Once);
    }

    [Fact]
    public async Task Mp4Endpoints_And_PresentationController_EnforceRolesInterruptOptionAndPlayCleanly()
    {
        using var factory = new TestWebApplicationFactory
        {
            ExtraConfiguration = new Dictionary<string, string?>
            {
                ["Presentation:Enabled"] = "true"
            }
        };

        var admin = await factory.SeedUserAsync("mp4_admin", "AdminPass123!", rankId: 3);
        var student = await factory.SeedUserAsync("mp4_student", "StudentPass123!", rankId: 1);

        var activeMusicStatus = new PlayerStatusDto(true, false, 50, false, "Url", "Music", "Band", 1000, 120_000);
        var mp4PlayingStatus = new PlayerStatusDto(true, false, 50, false, "LocalAudio", "Demo MP4", "Szkoła", 0, 60_000);
        var idleStatus = new PlayerStatusDto(false, false, 50, false, "None", null, null, 0, 0);

        factory.AudioPlayerMock.Setup(a => a.GetStatus()).Returns(idleStatus);
        factory.AudioPlayerMock.Setup(a => a.PlayFileOrUrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(ServiceResult<PlayerStatusDto>.Ok(mp4PlayingStatus, "Rozpoczęto odtwarzanie."));

        using var studentClient = factory.CreateClient();
        studentClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await LoginAsAsync(studentClient, student.UserLogin, "StudentPass123!"));

        using var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await LoginAsAsync(adminClient, admin.UserLogin, "AdminPass123!"));

        // 1. Uczeń nie może odpalać MP4 ani zmieniać trybu prezentacji
        Assert.Equal(HttpStatusCode.Forbidden,
            (await studentClient.PostAsJsonAsync("/api/player/play-mp4", new PlayMp4Dto("C:\\video\\demo.mp4"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await studentClient.PutAsJsonAsync("/api/presentation", new UpdatePresentationModeDto(false))).StatusCode);

        // 2. Walidacja formatu .mp4
        var badFormat = await adminClient.PostAsJsonAsync("/api/player/play-mp4", new PlayMp4Dto("https://cdn.example/song.mp3"));
        Assert.Equal(HttpStatusCode.BadRequest, badFormat.StatusCode);

        // 3. Gdy gra muzyka i interruptCurrentPlayback=false -> 409 Conflict bez przerywania muzyki
        factory.AudioPlayerMock.Setup(a => a.GetStatus()).Returns(activeMusicStatus);
        var conflictResp = await adminClient.PostAsJsonAsync("/api/player/play-mp4",
            new PlayMp4Dto("https://cdn.example/video.mp4?token=1", "Wideo", "Szkoła", InterruptCurrentPlayback: false));
        Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
        Assert.Equal("application/problem+json", conflictResp.Content.Headers.ContentType?.MediaType);
        factory.AudioPlayerMock.Verify(a => a.PlayFileOrUrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);

        // 4. Gdy interruptCurrentPlayback=true -> przerywa muzykę i puszcza MP4
        var okMp4 = await adminClient.PostAsJsonAsync("/api/player/play-mp4",
            new PlayMp4Dto("https://cdn.example/video.mp4?token=1", "Wideo", "Szkoła", InterruptCurrentPlayback: true));
        Assert.Equal(HttpStatusCode.OK, okMp4.StatusCode);
        factory.AudioPlayerMock.Verify(a => a.PlayFileOrUrlAsync("https://cdn.example/video.mp4?token=1", "Wideo", "Szkoła"), Times.Once);

        // 5. Status odtwarzacza w trybie prezentacji przy bezczynności nie zwraca błędu 503 Spotify
        factory.AudioPlayerMock.Setup(a => a.GetStatus()).Returns(idleStatus);
        var statusResp = await adminClient.GetAsync("/api/player/status");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);

        // 6. Przełącznik /api/presentation
        var presResp = await adminClient.PutAsJsonAsync("/api/presentation", new UpdatePresentationModeDto(false, true, true, true));
        Assert.Equal(HttpStatusCode.OK, presResp.StatusCode);
        var presDto = await presResp.Content.ReadFromJsonAsync<PresentationStatusResponseDto>();
        Assert.False(presDto!.Enabled);

        var publicGet = await studentClient.GetFromJsonAsync<PresentationStatusResponseDto>("/api/presentation");
        Assert.False(publicGet!.Enabled);

        // 7. Multipart /api/player/upload-mp4: walidacja .mp4, 409 przy aktywnej muzyce i Interrupt=false, 200 przy Interrupt=true
        var tempDir = Path.Combine(Path.GetTempPath(), $"sm_mp4_test_{Guid.NewGuid():N}");
        using var uploadFactory = new TestWebApplicationFactory
        {
            ExtraConfiguration = new Dictionary<string, string?>
            {
                ["Presentation:Enabled"] = "true",
                ["Audio:RecordingsDirectory"] = tempDir
            }
        };
        try
        {
            var uploadAdmin = await uploadFactory.SeedUserAsync("up_admin", "AdminPass123!", rankId: 3);
            uploadFactory.AudioPlayerMock.Setup(a => a.GetStatus()).Returns(activeMusicStatus);
            uploadFactory.AudioPlayerMock.Setup(a => a.PlayFileOrUrlAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
                .ReturnsAsync(ServiceResult<PlayerStatusDto>.Ok(mp4PlayingStatus, "OK"));

            using var upClient = uploadFactory.CreateClient();
            upClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", await LoginAsAsync(upClient, uploadAdmin.UserLogin, "AdminPass123!"));

            using var wrongForm = new MultipartFormDataContent();
            wrongForm.Add(new ByteArrayContent([1, 2, 3]), "File", "clip.mp3");
            Assert.Equal(HttpStatusCode.BadRequest, (await upClient.PostAsync("/api/player/upload-mp4", wrongForm)).StatusCode);

            using var noInterruptForm = new MultipartFormDataContent();
            noInterruptForm.Add(new ByteArrayContent([0, 0, 0, 24]), "File", "clip.mp4");
            noInterruptForm.Add(new StringContent("false"), "InterruptCurrentPlayback");
            Assert.Equal(HttpStatusCode.Conflict, (await upClient.PostAsync("/api/player/upload-mp4", noInterruptForm)).StatusCode);

            using var interruptForm = new MultipartFormDataContent();
            interruptForm.Add(new ByteArrayContent([0, 0, 0, 24]), "File", "clip.mp4");
            interruptForm.Add(new StringContent("true"), "InterruptCurrentPlayback");
            var upOk = await upClient.PostAsync("/api/player/upload-mp4", interruptForm);
            Assert.Equal(HttpStatusCode.OK, upOk.StatusCode);
            uploadFactory.AudioPlayerMock.Verify(
                a => a.PlayFileOrUrlAsync(It.Is<string>(p => p.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)), It.IsAny<string?>(), It.IsAny<string?>()),
                Times.Once);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AudioPlayerService_Mp4AndExtensionDetection_HandlesUrlsAndLocalPaths()
    {
        Assert.True(AudioPlayerService.IsMp4Media("C:\\videos\\intro.mp4"));
        Assert.True(AudioPlayerService.IsMp4Media("https://cdn.example.com/clips/intro.MP4?dl=1"));
        Assert.False(AudioPlayerService.IsMp4Media("https://cdn.example.com/audio/song.mp3"));
        Assert.False(AudioPlayerService.IsMp4Media("   "));

        Assert.Equal(".mp4", AudioPlayerService.ResolveTempDownloadExtension(new Uri("https://cdn.example/clip.mp4?v=2"), null));
        Assert.Equal(".mp4", AudioPlayerService.ResolveTempDownloadExtension(new Uri("https://cdn.example/stream"), "video/mp4"));
        Assert.Equal(".wav", AudioPlayerService.ResolveTempDownloadExtension(new Uri("https://cdn.example/bell.wav"), null));
        Assert.Equal(".mp3", AudioPlayerService.ResolveTempDownloadExtension(new Uri("https://cdn.example/stream"), null));
    }
}
