using Microsoft.Extensions.Options;
using schoolmusic_backend.Configuration;

namespace schoolmusic_backend.Services;

public sealed record PresentationModeSnapshot(
    bool Enabled,
    bool DatabaseOnlyTracks,
    bool CloseVotingOnBreakStart,
    bool IgnoreSongCooldown
);

public sealed record UpdatePresentationModeDto(
    bool Enabled,
    bool? DatabaseOnlyTracks = null,
    bool? CloseVotingOnBreakStart = null,
    bool? IgnoreSongCooldown = null
);

/// <summary>
/// Przechowuje i synchronizuje bieżącą konfigurację trybu prezentacji w pamięci procesu.
/// </summary>
public interface IPresentationModeService
{
    bool IsEnabled { get; }
    bool IsDatabaseOnlyTracksEnabled { get; }
    bool ShouldCloseVotingOnBreakStart { get; }
    bool ShouldIgnoreSongCooldown { get; }

    PresentationModeSnapshot GetSnapshot();
    PresentationModeSnapshot Update(UpdatePresentationModeDto dto);
}

public sealed class PresentationModeService : IPresentationModeService
{
    private readonly Lock _lock = new();
    private PresentationModeSnapshot _snapshot;

    public PresentationModeService(IOptions<PresentationOptions>? options = null)
    {
        var value = options?.Value ?? new PresentationOptions();
        _snapshot = new PresentationModeSnapshot(
            Enabled: value.Enabled,
            DatabaseOnlyTracks: value.DatabaseOnlyTracks,
            CloseVotingOnBreakStart: value.CloseVotingOnBreakStart,
            IgnoreSongCooldown: value.IgnoreSongCooldown);
    }

    public bool IsEnabled
    {
        get { lock (_lock) return _snapshot.Enabled; }
    }

    public bool IsDatabaseOnlyTracksEnabled
    {
        get { lock (_lock) return _snapshot.Enabled && _snapshot.DatabaseOnlyTracks; }
    }

    public bool ShouldCloseVotingOnBreakStart
    {
        get { lock (_lock) return _snapshot.Enabled && _snapshot.CloseVotingOnBreakStart; }
    }

    public bool ShouldIgnoreSongCooldown
    {
        get { lock (_lock) return _snapshot.Enabled && _snapshot.IgnoreSongCooldown; }
    }

    public PresentationModeSnapshot GetSnapshot()
    {
        lock (_lock) return _snapshot;
    }

    public PresentationModeSnapshot Update(UpdatePresentationModeDto dto)
    {
        lock (_lock)
        {
            _snapshot = new PresentationModeSnapshot(
                Enabled: dto.Enabled,
                DatabaseOnlyTracks: dto.DatabaseOnlyTracks ?? _snapshot.DatabaseOnlyTracks,
                CloseVotingOnBreakStart: dto.CloseVotingOnBreakStart ?? _snapshot.CloseVotingOnBreakStart,
                IgnoreSongCooldown: dto.IgnoreSongCooldown ?? _snapshot.IgnoreSongCooldown);
            return _snapshot;
        }
    }
}
