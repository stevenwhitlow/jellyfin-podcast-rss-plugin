using MediaBrowser.Controller.Entities.Audio;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PodcastRSS;

public sealed class AlbumReader(JellyfinLibraryAdapter library, MediaFileService files, ILogger<AlbumReader> logger)
{
    private int _warnedSkippedMedia;

    public bool AlbumExists(Guid id) => WithLibraryErrors(() => library.FindAlbum(id) is not null);

    public AlbumSearchPage Search(Guid? libraryId, string? search, int offset, int limit, CancellationToken cancellationToken) =>
        WithLibraryErrors(() => library.Search(libraryId, search, offset, limit, cancellationToken));

    public PodcastAlbum? Read(Guid albumId, CancellationToken ct) => WithLibraryErrors(() =>
    {
        ct.ThrowIfCancellationRequested();
        var album = library.FindAlbum(albumId);
        if (album is null) return null;
        var roots = library.Roots(album);
        if (roots.Length == 0 || !roots.Any(Directory.Exists)) { throw new LibraryUnavailableException(); }
        var episodes = new List<PodcastEpisode>();
        var storageFailure = false;
        foreach (var track in library.Tracks(album, ct))
        {
            ct.ThrowIfCancellationRequested();
            var source = JellyfinLibraryAdapter.AudioSource(track);
            if (source is null)
            {
                WarnSkipped();
                continue;
            }

            using var opened = files.Open(source.Value.Path, roots, source.Value.ContentType, artwork: false, out var outcome)?.Stream;
            if (opened is null)
            {
                if (outcome == OpenOutcome.StorageFailure) { storageFailure = true; }
                WarnSkipped();
                continue;
            }

            episodes.Add(new PodcastEpisode(track.Id, track.Name, track.Overview,
                AsOffset(track.PremiereDate), AsOffset(track.DateCreated), track.ParentIndexNumber, track.IndexNumber,
                track.RunTimeTicks, opened.Length, source.Value.ContentType));
        }

        // An album whose indexed tracks are all unsupported stays an empty feed,
        // but losing every otherwise eligible file to storage is an outage.
        if (episodes.Count == 0 && storageFailure) { throw new LibraryUnavailableException(); }

        ct.ThrowIfCancellationRequested();
        using var artwork = files.Open(JellyfinLibraryAdapter.ArtworkPath(album), library.ArtworkRoots(album), null, artwork: true)?.Stream;
        return new PodcastAlbum(album.Id, album.Name, album.Overview, JellyfinLibraryAdapter.Author(album), artwork is not null, episodes.ToArray());
    });

    public OpenMedia? OpenAudio(Guid albumId, Guid trackId, CancellationToken ct) => WithLibraryErrors(() =>
    {
        ct.ThrowIfCancellationRequested();
        var album = library.FindAlbum(albumId);
        if (album is null) return null;
        var track = library.FindTrack(album, trackId, ct);
        if (track is null) return null;
        var source = JellyfinLibraryAdapter.AudioSource(track);
        if (source is null)
        {
            WarnSkipped();
            return null;
        }

        return OpenChecked(source.Value.Path, library.Roots(album), source.Value.ContentType, false, ct);
    });

    public OpenMedia? OpenArtwork(Guid albumId, CancellationToken ct) => WithLibraryErrors(() =>
    {
        ct.ThrowIfCancellationRequested();
        var album = library.FindAlbum(albumId);
        return album is null ? null : OpenChecked(JellyfinLibraryAdapter.ArtworkPath(album), library.ArtworkRoots(album), null, true, ct);
    });

    private OpenMedia? OpenChecked(string? path, string[] roots, string? contentType, bool artwork, CancellationToken ct)
    {
        var result = files.Open(path, roots, contentType, artwork);
        if (ct.IsCancellationRequested)
        {
            result?.Stream.Dispose();
            ct.ThrowIfCancellationRequested();
        }

        return result;
    }

    private void WarnSkipped()
    {
        // A single sanitized warning per reader avoids log floods on repeated polls.
        if (Interlocked.Exchange(ref _warnedSkippedMedia, 1) == 0)
            logger.LogWarning("Some podcast tracks were skipped because their source is unsupported or unavailable.");
    }

    private static DateTimeOffset? AsOffset(DateTime? date)
    {
        if (!date.HasValue || date.Value == default) return null;
        var value = date.Value;
        return new DateTimeOffset(value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value).ToUniversalTime();
    }

    private static T WithLibraryErrors<T>(Func<T> action)
    {
        try { return action(); }
        catch (OperationCanceledException) { throw; }
        catch (LibraryUnavailableException) { throw; }
        catch (Exception) { throw new LibraryUnavailableException(); }
    }
}
