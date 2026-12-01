namespace Jellyfin.Plugin.PodcastRSS;

public sealed record PodcastAlbum(Guid Id, string Title, string? Description, string? Author,
    bool HasArtwork, IReadOnlyList<PodcastEpisode> Episodes);

public sealed record PodcastEpisode(Guid Id, string Title, string? Description,
    DateTimeOffset? PremiereDate, DateTimeOffset? DateCreated, int? Disc, int? Track,
    long? RuntimeTicks, long Length, string ContentType);

public sealed class LibraryUnavailableException : Exception;
