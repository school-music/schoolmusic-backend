namespace schoolmusic_backend.Configuration;

/// <summary>
/// Ustawienia uwierzytelniania lokalnego, logowania e-mailem, weryfikacji adresu i odzyskiwania hasła.
/// </summary>
public sealed class AuthOptions
{
    public const string SectionName = "Auth";
    public const string DefaultPublicBaseUrl = "http://localhost:8080";
    public const string DefaultPasswordResetUrlTemplate = "{baseUrl}/reset-password?token={token}";
    public const string DefaultEmailVerificationUrlTemplate = "{baseUrl}/verify-email?token={token}";
    public const string DefaultMobilePasswordResetUrlTemplate = "schoolmusic://reset-password?token={token}";
    public const string DefaultMobileEmailVerificationUrlTemplate = "schoolmusic://verify-email?token={token}";
    public const string DefaultMobileAppReturnUrl = "schoolmusic://";

    private static readonly string[] DefaultAllowedActionSchemes = ["https", "http", "schoolmusic"];
    private static readonly HashSet<string> BlockedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "javascript",
        "data",
        "vbscript",
        "file",
        "about"
    };

    public bool AllowLocalRegistration { get; set; }
    public bool EmailLoginEnabled { get; set; } = true;
    public int PasswordResetTokenMinutes { get; set; } = 15;
    public string? AdminDefaultResetPassword { get; set; }
    public bool IsAdminDefaultResetEnabled =>
        AdminDefaultResetPassword is { Length: >= 8 } password && !string.IsNullOrWhiteSpace(password);
    public int EmailVerificationTokenMinutes { get; set; } = 1440;
    public string PublicBaseUrl { get; set; } = DefaultPublicBaseUrl;
    public string PasswordResetUrlTemplate { get; set; } = DefaultPasswordResetUrlTemplate;
    public string EmailVerificationUrlTemplate { get; set; } = DefaultEmailVerificationUrlTemplate;
    public bool MobileDeepLinksEnabled { get; set; } = true;
    public string? MobilePasswordResetUrlTemplate { get; set; } = DefaultMobilePasswordResetUrlTemplate;
    public string? MobileEmailVerificationUrlTemplate { get; set; } = DefaultMobileEmailVerificationUrlTemplate;
    public string? MobileAppReturnUrl { get; set; } = DefaultMobileAppReturnUrl;
    public string[] AllowedActionSchemes { get; set; } = [.. DefaultAllowedActionSchemes];

    public string BuildPasswordResetUrl(string rawToken) =>
        BuildActionUrl(PasswordResetUrlTemplate, DefaultPasswordResetUrlTemplate, rawToken);

    public string BuildEmailVerificationUrl(string rawToken) =>
        BuildActionUrl(EmailVerificationUrlTemplate, DefaultEmailVerificationUrlTemplate, rawToken);

    public string? BuildMobilePasswordResetUrl(string rawToken) =>
        MobileDeepLinksEnabled
            ? BuildOptionalMobileActionUrl(MobilePasswordResetUrlTemplate, rawToken)
            : null;

    public string? BuildMobileEmailVerificationUrl(string rawToken) =>
        MobileDeepLinksEnabled
            ? BuildOptionalMobileActionUrl(MobileEmailVerificationUrlTemplate, rawToken)
            : null;

    public string? BuildMobileAppReturnUrl()
    {
        if (!MobileDeepLinksEnabled || string.IsNullOrWhiteSpace(MobileAppReturnUrl))
            return null;

        var candidate = MobileAppReturnUrl.Trim();
        return IsSafeActionUri(candidate, AllowedActionSchemes) ? candidate : null;
    }

    private string BuildActionUrl(string? template, string fallbackTemplate, string rawToken)
    {
        var effectiveTemplate = string.IsNullOrWhiteSpace(template) ? fallbackTemplate : template.Trim();
        var baseUrl = (string.IsNullOrWhiteSpace(PublicBaseUrl) ? DefaultPublicBaseUrl : PublicBaseUrl).Trim().TrimEnd('/');

        return effectiveTemplate
            .Replace("{baseUrl}", baseUrl, StringComparison.Ordinal)
            .Replace("{token}", Uri.EscapeDataString(rawToken), StringComparison.Ordinal);
    }

    private string? BuildOptionalMobileActionUrl(string? template, string rawToken)
    {
        if (string.IsNullOrWhiteSpace(template) || string.IsNullOrWhiteSpace(rawToken))
            return null;

        var resolved = BuildActionUrl(template, template, rawToken);
        return IsSafeActionUri(resolved, AllowedActionSchemes) ? resolved : null;
    }

    public bool IsAllowedActionUri(string? candidate) =>
        IsSafeActionUri(candidate, AllowedActionSchemes);

    public static bool IsSafeActionUri(string? candidate) =>
        IsSafeActionUri(candidate, DefaultAllowedActionSchemes);

    public static bool IsSafeActionUri(string? candidate, IEnumerable<string>? allowedSchemes)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        var trimmed = candidate.Trim();
        if (trimmed.Any(char.IsControl))
            return false;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo) || BlockedSchemes.Contains(uri.Scheme))
            return false;

        var effectiveAllowlist = (allowedSchemes ?? DefaultAllowedActionSchemes)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Where(s => !BlockedSchemes.Contains(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (effectiveAllowlist.Count == 0 || !effectiveAllowlist.Contains(uri.Scheme))
            return false;

        if ((uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) &&
            string.IsNullOrWhiteSpace(uri.Host))
        {
            return false;
        }

        return true;
    }
}
