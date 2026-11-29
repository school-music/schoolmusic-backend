namespace schoolmusic_backend.Configuration;

/// <summary>
/// Konfiguracja trybu prezentacji radiowęzła (kolejka z bazy danych odtwarzana przez LibVLC oraz odtwarzanie MP4 na żądanie).
/// </summary>
public sealed class PresentationOptions
{
    public const string SectionName = "Presentation";

    /// <summary>
    /// Włącza tryb prezentacji: odtwarzanie przerw przez LibVLC z linków z bazy danych zamiast Spotify Connect.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Ogranicza zgłaszanie i głosowanie wyłącznie do utworów zapisanych w bazie danych i posiadających adres audio (SongUrl).
    /// </summary>
    public bool DatabaseOnlyTracks { get; set; } = true;

    /// <summary>
    /// Zamyka głosowanie dla danej przerwy wraz z jej startem (VoteEnds / StartAt), także przy włączonym trybie poza harmonogramem.
    /// </summary>
    public bool CloseVotingOnBreakStart { get; set; } = true;

    /// <summary>
    /// Pomija 24-godzinną blokadę powtarzania utworów, aby umożliwić wielokrotne testy podczas prezentacji.
    /// </summary>
    public bool IgnoreSongCooldown { get; set; } = true;
}
