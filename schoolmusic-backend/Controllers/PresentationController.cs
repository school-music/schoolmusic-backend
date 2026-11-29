using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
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

/// <summary>
/// Zarządza trybem prezentacji radiowęzła (odtwarzanie przerw przez LibVLC z linków z bazy danych).
/// </summary>
[ApiController]
[Route("api/presentation")]
[Authorize]
[Produces("application/json")]
public sealed class PresentationController(
    IPresentationModeService presentationMode,
    IAudioPlayerService audioPlayer,
    IBreakSchedulerService? scheduler = null,
    ISystemStatusService? statusService = null) : ControllerBase
{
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
