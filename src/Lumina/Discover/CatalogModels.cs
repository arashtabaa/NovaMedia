using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Lumina.Discover;

public enum CatalogSource
{
    Tmdb,
    Cinemeta,
}

public enum FallbackReason
{
    None,
    NoApiKey,
    InvalidKey,
    RateLimited,
    Timeout,
    NetworkError,
    ServiceError,
}

public static class CatalogKind
{
    public const string Movie = "movie";
    public const string Show = "show";

    public static string Normalize(string? raw) =>
        raw is "tv" or "series" or "show" ? Show : Movie;

    public static string Display(string kind) =>
        Normalize(kind) == Show ? "TV show" : "Movie";
}

/// <summary>A single Discover catalog card. Completely independent of local <c>LibraryEntry</c> / <c>MediaItem</c>.</summary>
public sealed class CatalogItem : INotifyPropertyChanged
{
    string? _localPosterPath;
    bool _inLibrary;

    public required CatalogSource Source { get; init; }
    public required string Kind { get; init; }
    public long? TmdbId { get; init; }
    public string? ImdbId { get; init; }
    public required string Title { get; init; }
    public string? Overview { get; init; }
    public string? PosterUrl { get; init; }
    public string? BackdropUrl { get; init; }
    public double Rating { get; init; }
    public int? Year { get; init; }
    public IReadOnlyList<string> Genres { get; init; } = Array.Empty<string>();

    /// <summary>Stable key scoped to the originating source so TMDB and Cinemeta entries never collide.</summary>
    public string Key => Source == CatalogSource.Tmdb
        ? $"tmdb:{Kind}:{TmdbId ?? 0}"
        : $"cinemeta:{Kind}:{ImdbId ?? Title}";

    public bool IsShow => Kind == CatalogKind.Show;
    public string YearText => Year is > 0 ? Year.Value.ToString() : "";
    public string RatingText => Rating > 0 ? $"{Rating:0.0}" : "";
    public bool HasYearAndRating => Year is > 0 && Rating > 0;
    public string Subtitle => string.Join(" · ", new[] { YearText, Rating > 0 ? $"★ {Rating:0.0}" : "" }.Where(s => s.Length > 0));
    public string SourceBadge => Source == CatalogSource.Tmdb ? "TMDB" : "Cinemeta";

    /// <summary>Local path inside the dedicated 150 MiB Discover cache once fetched asynchronously.</summary>
    public string? LocalPosterPath
    {
        get => _localPosterPath;
        set
        {
            if (_localPosterPath == value) return;
            _localPosterPath = value;
            OnPropertyChanged();
        }
    }

    public bool InLibrary
    {
        get => _inLibrary;
        set
        {
            if (_inLibrary == value) return;
            _inLibrary = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record CatalogGenre(string Id, string Name, string Kind, CatalogSource Source);

public sealed record CatalogSeason(int SeasonNumber, string Name, int EpisodeCount, string? AirDate = null);

public sealed class CatalogEpisode : INotifyPropertyChanged
{
    string? _localStillPath;

    public int Season { get; init; }
    public int Episode { get; init; }
    public string Name { get; init; } = "";
    public string? Overview { get; init; }
    public string? StillUrl { get; init; }
    public string? AirDate { get; init; }
    public int? RuntimeMinutes { get; init; }
    public double? Rating { get; init; }

    public string Code => $"S{Season:00}E{Episode:00}";
    public string RowTitle => string.IsNullOrWhiteSpace(Name) ? $"Episode {Episode}" : $"{Episode}. {Name}";
    public string MetaLine => string.Join("  ·  ", new[]
    {
        AirDate,
        RuntimeMinutes is > 0 ? $"{RuntimeMinutes} min" : null,
        Rating is > 0 ? $"★ {Rating:0.0}" : null,
    }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public string? LocalStillPath
    {
        get => _localStillPath;
        set
        {
            if (_localStillPath == value) return;
            _localStillPath = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class CatalogCastMember : INotifyPropertyChanged
{
    string? _localPhotoPath;

    public CatalogCastMember(string name, string role, string? photoUrl, long? tmdbPersonId = null)
    {
        Name = name;
        Role = role;
        PhotoUrl = photoUrl;
        TmdbPersonId = tmdbPersonId;
    }

    public string Name { get; }
    public string Role { get; }
    public string? PhotoUrl { get; }
    public long? TmdbPersonId { get; }

    public string Initials
    {
        get
        {
            var parts = Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 0 ? "?" : parts.Length == 1
                ? char.ToUpperInvariant(parts[0][0]).ToString()
                : $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
        }
    }

    public System.Windows.Visibility InitialsShown =>
        string.IsNullOrEmpty(_localPhotoPath) ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

    public string? LocalPhotoPath
    {
        get => _localPhotoPath;
        set
        {
            if (_localPhotoPath == value) return;
            _localPhotoPath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(InitialsShown));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record CatalogDetail(
    CatalogItem Item,
    string? Tagline,
    int? RuntimeMinutes,
    string? Certification,
    string? LogoUrl,
    string? TrailerKey,
    IReadOnlyList<CatalogCastMember> Cast,
    IReadOnlyList<CatalogSeason> Seasons,
    IReadOnlyDictionary<int, IReadOnlyList<CatalogEpisode>>? PreloadedEpisodes = null);

public sealed record CatalogPage(
    IReadOnlyList<CatalogItem> Items,
    int Page,
    bool HasMore,
    CatalogSource Source,
    FallbackReason FallbackReason = FallbackReason.None);

public sealed record CatalogRow(string Title, string RowKey, string Kind, IReadOnlyList<CatalogItem> Items, CatalogSource Source);

public sealed record CatalogHome(
    CatalogSource Source,
    FallbackReason FallbackReason,
    IReadOnlyList<CatalogRow> Rows,
    IReadOnlyList<CatalogGenre> MovieGenres,
    IReadOnlyList<CatalogGenre> ShowGenres);
