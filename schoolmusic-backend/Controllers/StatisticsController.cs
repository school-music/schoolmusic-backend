using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using schoolmusic_backend.Extensions;
using schoolmusic_backend.Services;

namespace schoolmusic_backend.Controllers
{
    /// <summary>
    /// Kontroler API udostępniający dzienną aktywność i statystyki panelu administratora.
    /// </summary>
    [Route("api/statistics")]
    [ApiController]
    [Authorize]
    [Produces("application/json")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public class StatisticsController : ControllerBase
    {
        private readonly IStatisticsService _statisticsService;

        public StatisticsController(IStatisticsService statisticsService)
        {
            _statisticsService = statisticsService;
        }

        /// <summary>
        /// Zwraca komplet statystyk dla dashboardu: liczbę oddanych głosów, rozkład gatunków,
        /// aktywność z ostatnich 7 dni oraz TOP 10 najczęściej odtwarzanych utworów i wykonawców.
        /// </summary>
        [HttpGet("dashboard")]
        [Authorize(Roles = "admin,head_admin")]
        [ProducesResponseType<DashboardStatisticsDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
        public Task<IActionResult> GetDashboard(CancellationToken cancellationToken) =>
            GetStatisticsAsync(dashboard => dashboard, cancellationToken);

        /// <summary>
        /// Zwraca dzienną liczbę odtworzeń i głosów z ostatnich 7 dni.
        /// </summary>
        [HttpGet("activity")]
        [ProducesResponseType<IReadOnlyList<DailyActivityDto>>(StatusCodes.Status200OK)]
        [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
        public Task<IActionResult> GetActivity(CancellationToken cancellationToken) =>
            GetStatisticsAsync(dashboard => dashboard.DailyActivity, cancellationToken);

        private async Task<IActionResult> GetStatisticsAsync(
            Func<DashboardStatisticsDto, object> select,
            CancellationToken cancellationToken)
        {
            try
            {
                var dashboard = await _statisticsService.GetDashboardAsync(cancellationToken);
                return Ok(select(dashboard));
            }
            catch (StatisticsUnavailableException ex)
            {
                Response.Headers.RetryAfter = "15";
                return this.Create(
                    StatusCodes.Status503ServiceUnavailable,
                    ex.Message,
                    extensions: new Dictionary<string, object?>
                    {
                        ["isAvailable"] = false,
                        ["retryAfter"] = 15
                    });
            }
        }
    }
}
