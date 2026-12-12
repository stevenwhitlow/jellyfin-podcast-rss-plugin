namespace Jellyfin.Plugin.PodcastRSS;

public sealed record PodcastAlbum(Guid Id, string Title, string? Description, string? Author,
    bool HasArtwork, IReadOnlyList<PodcastEpisode> Episodes)
{
    internal int IneligibleTracks { get; init; }
    internal int UnavailableTracks { get; init; }
    internal TimeSpan MediaInspection { get; init; }
}

public sealed record PodcastEpisode(Guid Id, string Title, string? Description,
    DateTimeOffset? PremiereDate, DateTimeOffset? DateCreated, int? Disc, int? Track,
    long? RuntimeTicks, long Length, string ContentType);

public sealed class LibraryUnavailableException : Exception
{
    internal FailureKind Kind { get; }

    internal LibraryUnavailableException(FailureKind kind = FailureKind.LibraryQuery, Exception? cause = null)
        : base("Library is temporarily unavailable.", cause) => Kind = kind;
}
