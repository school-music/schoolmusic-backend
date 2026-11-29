using System.Net;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using schoolmusic_backend.Configuration;
using schoolmusic_backend.Services;

namespace schoolmusic_backend.Controllers;

/// <summary>
/// Publiczne strony HTML obsługujące linki wysyłane w wiadomościach e-mail
/// (weryfikacja adresu e-mail i reset hasła) z formularzem w przeglądarce,
/// podglądem tokenu oraz opcjonalnym przyciskiem głębokiego linku do aplikacji mobilnej.
/// </summary>
[AllowAnonymous]
[ApiExplorerSettings(IgnoreApi = true)]
public sealed class AuthPagesController(
    IOptions<AuthOptions> authOptions,
    IEmailVerificationService emailVerificationService,
    IPasswordRecoveryService passwordRecoveryService) : ControllerBase
{
    private readonly AuthOptions _authOptions = authOptions.Value;

    /// <summary>
    /// Wyświetla stronę potwierdzenia weryfikacji adresu e-mail bez zużywania jednorazowego tokenu w żądaniu GET.
    /// </summary>
    [HttpGet("/verify-email")]
    public IActionResult VerifyEmailPage([FromQuery] string? token = null)
    {
        var trimmedToken = token?.Trim() ?? string.Empty;
        var notice = string.IsNullOrEmpty(trimmedToken)
            ? "Brak tokenu weryfikacyjnego w adresie URL. Wklej token poniżej lub wyślij link ponownie w aplikacji."
            : null;

        return HtmlResult(
            StatusCodes.Status200OK,
            RenderVerifyEmailForm(trimmedToken, notice, isError: false));
    }

    /// <summary>
    /// Realizuje jednorazową weryfikację adresu e-mail z formularza WWW.
    /// </summary>
    [HttpPost("/verify-email")]
    [EnableRateLimiting("auth-recovery")]
    public async Task<IActionResult> VerifyEmailSubmit(
        [FromForm] string? token = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedToken = token?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedToken))
        {
            return HtmlResult(
                StatusCodes.Status400BadRequest,
                RenderVerifyEmailForm(string.Empty, "Token weryfikacyjny jest wymagany.", isError: true));
        }

        var result = await emailVerificationService.VerifyTokenAsync(trimmedToken, cancellationToken);
        if (!result.Success || result.Data == null)
        {
            return HtmlResult(
                result.StatusCode,
                RenderVerifyEmailForm(
                    trimmedToken,
                    result.Message ?? "Nie udało się zweryfikować adresu e-mail.",
                    isError: true));
        }

        var verifiedEmail = WebUtility.HtmlEncode(result.Data.Email);
        var message = WebUtility.HtmlEncode(result.Data.Message);
        var body = new StringBuilder()
            .Append("<div class=\"alert alert-success\">")
            .Append(message)
            .Append("</div>")
            .Append("<p class=\"muted\">Zweryfikowany adres: <strong>")
            .Append(verifiedEmail)
            .Append("</strong></p>")
            .Append("<p class=\"muted\">Możesz teraz wrócić do aplikacji SchoolMusic i zalogować się tym adresem e-mail.</p>");

        AppendReturnToAppButton(body, _authOptions.BuildMobileAppReturnUrl());

        return HtmlResult(
            StatusCodes.Status200OK,
            RenderDocument("Adres e-mail zweryfikowany", "Adres e-mail zweryfikowany", body.ToString()));
    }

    /// <summary>
    /// Wyświetla formularz ustawienia nowego hasła dla jednorazowego tokenu z wiadomości e-mail.
    /// </summary>
    [HttpGet("/reset-password")]
    public IActionResult ResetPasswordPage([FromQuery] string? token = null)
    {
        var trimmedToken = token?.Trim() ?? string.Empty;
        var notice = string.IsNullOrEmpty(trimmedToken)
            ? "Brak tokenu resetu hasła w adresie URL. Wklej token poniżej lub wygeneruj nowy link w aplikacji."
            : null;

        return HtmlResult(
            StatusCodes.Status200OK,
            RenderResetPasswordForm(trimmedToken, notice, isError: false));
    }

    /// <summary>
    /// Zapisuje nowe hasło użytkownika na podstawie formularza WWW i unieważnia poprzednie sesje.
    /// </summary>
    [HttpPost("/reset-password")]
    [EnableRateLimiting("auth-recovery")]
    public async Task<IActionResult> ResetPasswordSubmit(
        [FromForm] string? token = null,
        [FromForm] string? newPassword = null,
        [FromForm] string? confirmPassword = null,
        CancellationToken cancellationToken = default)
    {
        var trimmedToken = token?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedToken))
        {
            return HtmlResult(
                StatusCodes.Status400BadRequest,
                RenderResetPasswordForm(string.Empty, "Jednorazowy token resetu hasła jest wymagany.", isError: true));
        }

        if (!string.Equals(newPassword, confirmPassword, StringComparison.Ordinal))
        {
            return HtmlResult(
                StatusCodes.Status400BadRequest,
                RenderResetPasswordForm(trimmedToken, "Podane hasła nie są identyczne.", isError: true));
        }

        var result = await passwordRecoveryService.ConfirmRecoveryAsync(
            trimmedToken,
            newPassword ?? string.Empty,
            cancellationToken);

        if (!result.Success)
        {
            return HtmlResult(
                result.StatusCode,
                RenderResetPasswordForm(
                    trimmedToken,
                    result.Message ?? "Nie udało się zresetować hasła.",
                    isError: true));
        }

        var message = WebUtility.HtmlEncode(result.Data ?? "Hasło zostało pomyślnie zmienione. Zaloguj się nowym hasłem.");
        var body = new StringBuilder()
            .Append("<div class=\"alert alert-success\">")
            .Append(message)
            .Append("</div>")
            .Append("<p class=\"muted\">Wszystkie wcześniejsze sesje zostały wylogowane ze względów bezpieczeństwa. Wróć do aplikacji SchoolMusic i zaloguj się nowym hasłem.</p>");

        AppendReturnToAppButton(body, _authOptions.BuildMobileAppReturnUrl());

        return HtmlResult(
            StatusCodes.Status200OK,
            RenderDocument("Hasło zostało zmienione", "Hasło zostało zmienione", body.ToString()));
    }

    private string RenderVerifyEmailForm(string token, string? statusMessage, bool isError)
    {
        var body = new StringBuilder();
        AppendAlert(body, statusMessage, isError);

        var mobileUrl = _authOptions.BuildMobileEmailVerificationUrl(token);
        var hasMobileCta = AppendMobilePrimarySection(
            body,
            token,
            mobileUrl,
            "Otwórz w aplikacji SchoolMusic, aby automatycznie potwierdzić adres e-mail.");

        if (hasMobileCta)
        {
            body.Append("<div class=\"divider\"><span>albo dokończ w przeglądarce</span></div>");
        }
        else
        {
            body.Append("<p class=\"muted\">Kliknij przycisk poniżej, aby potwierdzić przypisanie adresu e-mail do konta SchoolMusic.</p>");
        }

        body.Append("<form method=\"post\" action=\"/verify-email\">");
        AppendTokenInputOrHidden(body, token, "Token weryfikacyjny");
        body.Append("<button type=\"submit\" class=\"")
            .Append(hasMobileCta ? "btn-secondary" : "btn-primary")
            .Append("\">Potwierdź adres e-mail</button>");
        body.Append("</form>");

        AppendMobileTokenCopySection(body, token, "Token weryfikacyjny");

        return RenderDocument("Weryfikacja adresu e-mail", "Potwierdź adres e-mail", body.ToString());
    }

    private string RenderResetPasswordForm(string token, string? statusMessage, bool isError)
    {
        var body = new StringBuilder();
        AppendAlert(body, statusMessage, isError);

        var mobileUrl = _authOptions.BuildMobilePasswordResetUrl(token);
        var hasMobileCta = AppendMobilePrimarySection(
            body,
            token,
            mobileUrl,
            "Otwórz w aplikacji SchoolMusic, aby ustawić nowe hasło bezpośrednio na telefonie.");

        if (hasMobileCta)
        {
            body.Append("<div class=\"divider\"><span>albo ustaw hasło w przeglądarce</span></div>");
        }
        else
        {
            body.Append("<p class=\"muted\">Ustaw nowe hasło do swojego lokalnego konta SchoolMusic.</p>");
        }

        body.Append("<form method=\"post\" action=\"/reset-password\">");
        AppendTokenInputOrHidden(body, token, "Token resetu hasła");
        body.Append("<div class=\"field\">");
        body.Append("<label for=\"newPassword\">Nowe hasło</label>");
        body.Append("<p id=\"password-constraints\" class=\"field-hint\">Minimum 8 znaków.</p>");
        body.Append("<input id=\"newPassword\" name=\"newPassword\" type=\"password\" minlength=\"8\" required autocomplete=\"new-password\" aria-describedby=\"password-constraints\" />");
        body.Append("</div>");
        body.Append("<div class=\"field\">");
        body.Append("<label for=\"confirmPassword\">Powtórz nowe hasło</label>");
        body.Append("<input id=\"confirmPassword\" name=\"confirmPassword\" type=\"password\" minlength=\"8\" required autocomplete=\"new-password\" enterkeyhint=\"done\" />");
        body.Append("</div>");
        body.Append("<button type=\"submit\" class=\"")
            .Append(hasMobileCta ? "btn-secondary" : "btn-primary")
            .Append("\">Ustaw nowe hasło</button>");
        body.Append("</form>");

        AppendMobileTokenCopySection(body, token, "Token resetu hasła");

        return RenderDocument("Reset hasła", "Ustaw nowe hasło", body.ToString());
    }

    private static void AppendAlert(StringBuilder body, string? message, bool isError)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        var cssClass = isError ? "alert alert-error" : "alert alert-info";
        var roleAttr = isError ? " role=\"alert\"" : string.Empty;
        body.Append("<div class=\"")
            .Append(cssClass)
            .Append('\"')
            .Append(roleAttr)
            .Append('>')
            .Append(WebUtility.HtmlEncode(message))
            .Append("</div>");
    }

    private static void AppendTokenInputOrHidden(StringBuilder body, string token, string label)
    {
        var encoded = WebUtility.HtmlEncode(token);
        if (string.IsNullOrEmpty(token))
        {
            body.Append("<div class=\"field\">");
            body.Append("<label for=\"token\">").Append(WebUtility.HtmlEncode(label)).Append("</label>");
            body.Append("<input id=\"token\" name=\"token\" type=\"text\" required autocomplete=\"one-time-code\" autocorrect=\"off\" autocapitalize=\"none\" spellcheck=\"false\" placeholder=\"Wklej token z wiadomości e-mail\" />");
            body.Append("</div>");
        }
        else
        {
            body.Append("<input type=\"hidden\" name=\"token\" value=\"").Append(encoded).Append("\" />");
        }
    }

    private static bool AppendMobilePrimarySection(
        StringBuilder body,
        string token,
        string? mobileUrl,
        string description)
    {
        if (string.IsNullOrEmpty(token) || string.IsNullOrWhiteSpace(mobileUrl))
            return false;

        body.Append("<section class=\"mobile-hero\" aria-labelledby=\"mobile-action-heading\">");
        body.Append("<h2 id=\"mobile-action-heading\">Aplikacja mobilna SchoolMusic</h2>");
        body.Append("<p class=\"muted\">").Append(WebUtility.HtmlEncode(description)).Append("</p>");
        body.Append("<p><a class=\"btn-primary\" href=\"")
            .Append(WebUtility.HtmlEncode(mobileUrl))
            .Append("\">Otwórz w aplikacji SchoolMusic</a></p>");
        body.Append("<p class=\"field-hint\">Jeśli korzystasz z komputera lub nie masz zainstalowanej aplikacji, użyj formularza poniżej.</p>");
        body.Append("</section>");
        return true;
    }

    private static void AppendMobileTokenCopySection(StringBuilder body, string token, string tokenLabel)
    {
        if (string.IsNullOrEmpty(token))
            return;

        body.Append("<div class=\"divider\"><span>lub skopiuj token ręcznie</span></div>");
        body.Append("<div class=\"mobile-box\">");
        body.Append("<h2>Ręczne wpisanie w aplikacji</h2>");
        body.Append("<p class=\"field-hint\">Możesz skopiować jednorazowy token i wkleić go ręcznie w aplikacji mobilnej.</p>");
        body.Append("<div class=\"field\">");
        body.Append("<label for=\"mobileToken\">").Append(WebUtility.HtmlEncode(tokenLabel)).Append("</label>");
        body.Append("<input id=\"mobileToken\" type=\"text\" readonly autocorrect=\"off\" autocapitalize=\"none\" spellcheck=\"false\" value=\"")
            .Append(WebUtility.HtmlEncode(token))
            .Append("\" />");
        body.Append("</div>");
        body.Append("</div>");
    }

    private static void AppendReturnToAppButton(StringBuilder body, string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
            return;

        body.Append("<p class=\"action-top\"><a class=\"btn-primary\" href=\"")
            .Append(WebUtility.HtmlEncode(returnUrl))
            .Append("\">Wróć do aplikacji SchoolMusic</a></p>");
    }

    private static string RenderDocument(string title, string heading, string bodyHtml)
    {
        var safeTitle = WebUtility.HtmlEncode(title);
        var safeHeading = WebUtility.HtmlEncode(heading);

        return $$"""
<!DOCTYPE html>
<html lang="pl">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <meta name="referrer" content="no-referrer" />
  <title>{{safeTitle}} — SchoolMusic</title>
  <style>
    :root {
      color-scheme: light dark;
      --bg: #f4f6f9;
      --card: #ffffff;
      --surface-subtle: #eff6ff;
      --text: #111827;
      --muted: #4b5563;
      --border: #d1d5db;
      --border-input: #6b7280;
      --primary: #2563eb;
      --primary-hover: #1d4ed8;
      --focus: #1d4ed8;
      --success-bg: #ecfdf5;
      --success-border: #10b981;
      --success-text: #065f46;
      --error-bg: #fef2f2;
      --error-border: #ef4444;
      --error-text: #991b1b;
      --info-bg: #eff6ff;
      --info-border: #3b82f6;
      --info-text: #1e40af;
    }
    @media (prefers-color-scheme: dark) {
      :root {
        --bg: #0f172a;
        --card: #1e293b;
        --surface-subtle: #172554;
        --text: #f8fafc;
        --muted: #cbd5e1;
        --border: #334155;
        --border-input: #64748b;
        --primary: #3b82f6;
        --primary-hover: #2563eb;
        --focus: #93c5fd;
        --success-bg: #064e3b;
        --success-border: #10b981;
        --success-text: #d1fae5;
        --error-bg: #7f1d1d;
        --error-border: #f87171;
        --error-text: #fee2e2;
        --info-bg: #1e3a8a;
        --info-border: #60a5fa;
        --info-text: #dbeafe;
      }
    }
    * { box-sizing: border-box; }
    body {
      margin: 0;
      min-height: 100vh;
      display: flex;
      align-items: center;
      justify-content: center;
      padding: 1.5rem;
      font-family: system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
      background: var(--bg);
      color: var(--text);
      line-height: 1.5;
    }
    .card {
      width: 100%;
      max-width: 460px;
      background: var(--card);
      border: 1px solid var(--border);
      border-radius: 14px;
      padding: 1.75rem;
      box-shadow: 0 10px 25px rgba(0, 0, 0, 0.08);
    }
    .brand {
      font-size: 0.85rem;
      font-weight: 700;
      letter-spacing: 0.04em;
      text-transform: uppercase;
      color: var(--primary);
      margin-bottom: 0.4rem;
    }
    h1 {
      margin: 0 0 0.75rem;
      font-size: 1.4rem;
      line-height: 1.25;
    }
    h2 {
      margin: 0 0 0.4rem;
      font-size: 1rem;
    }
    p { margin: 0 0 0.9rem; }
    .muted { color: var(--muted); font-size: 0.95rem; }
    .field-hint { color: var(--muted); font-size: 0.85rem; margin: 0 0 0.4rem; }
    .mobile-hero {
      background: var(--surface-subtle);
      border: 1px solid var(--info-border);
      border-radius: 10px;
      padding: 1rem;
      margin-block-end: 1rem;
    }
    .mobile-hero > p:last-child { margin-bottom: 0; }
    .action-top { margin-top: 1.1rem; }
    .field { margin-bottom: 1.1rem; }
    label {
      display: block;
      font-size: 0.9rem;
      font-weight: 600;
      margin-bottom: 0.3rem;
    }
    input {
      width: 100%;
      min-block-size: 48px;
      padding: 0.65rem 0.75rem;
      border: 1px solid var(--border-input);
      border-radius: 8px;
      background: transparent;
      color: var(--text);
      font: inherit;
      font-size: max(1rem, 1em);
    }
    input:user-invalid {
      border-color: var(--error-border);
    }
    input[readonly] {
      font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
      font-size: max(0.88rem, 0.88em);
      user-select: all;
    }
    .btn-primary, .btn-secondary {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      width: 100%;
      min-block-size: 48px;
      padding: 0.75rem 1rem;
      border-radius: 8px;
      font: inherit;
      font-size: 1rem;
      font-weight: 600;
      text-align: center;
      text-decoration: none;
      cursor: pointer;
    }
    .btn-primary {
      border: none;
      background: var(--primary);
      color: #ffffff;
    }
    .btn-primary:hover { background: var(--primary-hover); }
    .btn-secondary {
      border: 1px solid var(--border-input);
      color: var(--text);
      background: transparent;
    }
    .btn-secondary:hover {
      background: var(--bg);
    }
    :where(a:any-link, button, input):focus-visible {
      outline: 3px solid var(--focus);
      outline-offset: 2px;
    }
    @media (pointer: coarse) {
      input, .btn-primary, .btn-secondary {
        min-block-size: 52px;
      }
    }
    .alert {
      padding: 0.8rem 0.9rem;
      border-radius: 8px;
      border-left: 4px solid;
      margin-bottom: 1rem;
      font-size: 0.92rem;
    }
    .alert-success { background: var(--success-bg); border-color: var(--success-border); color: var(--success-text); }
    .alert-error { background: var(--error-bg); border-color: var(--error-border); color: var(--error-text); }
    .alert-info { background: var(--info-bg); border-color: var(--info-border); color: var(--info-text); }
    .divider {
      display: flex;
      align-items: center;
      gap: 0.75rem;
      color: var(--muted);
      font-size: 0.85rem;
      margin: 1.25rem 0 1rem;
    }
    .divider::before, .divider::after {
      content: "";
      flex: 1;
      height: 1px;
      background: var(--border);
    }
  </style>
</head>
<body>
  <main class="card">
    <div class="brand">SchoolMusic</div>
    <h1>{{safeHeading}}</h1>
    {{bodyHtml}}
  </main>
</body>
</html>
""";
    }

    private ContentResult HtmlResult(int statusCode, string html)
    {
        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["X-Frame-Options"] = "DENY";
        Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";

        return new ContentResult
        {
            StatusCode = statusCode,
            ContentType = "text/html; charset=utf-8",
            Content = html
        };
    }
}
