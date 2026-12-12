using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.PodcastRSS;

public sealed record AlbumSearchItem(Guid Id, string Name, string? Artist, string? Library);

public sealed record AlbumLibrary(Guid Id, string Name);

public sealed record AlbumSearchPage(IReadOnlyList<AlbumSearchItem> Items, bool HasMore, IReadOnlyList<AlbumLibrary> Libraries);

public sealed class JellyfinLibraryAdapter(ILibraryManager library, IServerApplicationPaths paths)
{
    private const int TrackPageSize = 256;
    private const int MaximumIndexedTracks = 25_000;

    internal MusicAlbum? FindAlbum(Guid id) => id != Guid.Empty
        && library.GetItemById(id) is MusicAlbum { IsVirtualItem: false, SourceType: SourceType.Library } album
        ? album
        : null;

    internal AlbumSearchPage Search(Guid? libraryId, string? search, int offset, int limit, CancellationToken ct)
    {
        var folders = library.GetVirtualFolders(false)
            .Where(folder => folder.CollectionType == CollectionTypeOptions.music)
            .Select(folder => Guid.TryParse(folder.ItemId, out var id) && library.GetItemById(id) is CollectionFolder collection
                ? (collection, Name: folder.Name)
                : default)
            .Where(folder => folder.collection is not null)
            .OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(folder => folder.collection!.Id)
            .ToArray();
        var choices = Array.ConvertAll(folders, folder => new AlbumLibrary(folder.collection!.Id, folder.Name!));
        var scope = folders.Where(folder => !libraryId.HasValue || folder.collection!.Id == libraryId.Value)
            .SelectMany(folder => folder.collection!.PhysicalFolderIds)
            .Distinct()
            .ToArray();
        ct.ThrowIfCancellationRequested();
        if (scope.Length == 0)
        {
            return new AlbumSearchPage([], false, choices);
        }

        limit = Math.Clamp(limit, 1, 100);
        var items = library.GetItemList(new InternalItemsQuery
        {
            TopParentIds = scope,
            IncludeItemTypes = [BaseItemKind.MusicAlbum],
            IsVirtualItem = false,
            GroupByPresentationUniqueKey = false,
            SearchTerm = string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
            OrderBy = [(ItemSortBy.SortName, SortOrder.Ascending), (ItemSortBy.AlbumArtist, SortOrder.Ascending), (ItemSortBy.DateCreated, SortOrder.Ascending)],
            StartIndex = Math.Max(0, offset),
            Limit = limit + 1
        });
        var result = new List<AlbumSearchItem>(Math.Min(limit, items.Count));
        for (var i = 0; i < Math.Min(limit, items.Count); i++)
        {
            ct.ThrowIfCancellationRequested();
            if (items[i] is not MusicAlbum album)
            {
                throw new LibraryUnavailableException();
            }

            var topParentId = album.GetTopParent()?.Id;
            var folder = folders.FirstOrDefault(entry => (!libraryId.HasValue || entry.collection!.Id == libraryId.Value)
                && topParentId is Guid parent && entry.collection!.PhysicalFolderIds.Contains(parent));
            result.Add(new AlbumSearchItem(album.Id, album.Name, Author(album), folder.Name));
        }

        return new AlbumSearchPage(result, items.Count > limit, choices);
    }

    internal IEnumerable<Audio> Tracks(MusicAlbum album, CancellationToken ct)
    {
        var seen = new HashSet<Guid>();
        var offset = 0;
        int? total = null;
        do
        {
            ct.ThrowIfCancellationRequested();
            var query = TrackQuery(album.Id);
            query.StartIndex = offset;
            query.Limit = TrackPageSize;
            query.EnableTotalRecordCount = true;
            // Jellyfin has no ID sort. Use supported metadata keys and verify that
            // the pages accounted for the entire indexed result without duplicate loss.
            query.OrderBy = [(ItemSortBy.SortName, SortOrder.Ascending), (ItemSortBy.ParentIndexNumber, SortOrder.Ascending),
                (ItemSortBy.IndexNumber, SortOrder.Ascending), (ItemSortBy.DateCreated, SortOrder.Ascending)];
            var page = library.GetItemsResult(query);
            total ??= page.TotalRecordCount;
            if (total > MaximumIndexedTracks) { throw new LibraryUnavailableException(FailureKind.TrackLimitExceeded); }
            if (total < 0 || total != page.TotalRecordCount
                || page.Items.Count != Math.Min(TrackPageSize, total.Value - offset))
            {
                throw new LibraryUnavailableException();
            }

            foreach (var item in page.Items)
            {
                ct.ThrowIfCancellationRequested();
                if (item is not Audio track || track.Id == Guid.Empty)
                {
                    throw new LibraryUnavailableException();
                }

                if (seen.Add(track.Id) && IsMember(album, track))
                {
                    yield return track;
                }
            }

            offset += page.Items.Count;
            if (seen.Count != offset)
            {
                throw new LibraryUnavailableException();
            }
        }
        while (offset < total);
    }

    internal Audio? FindTrack(MusicAlbum album, Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (id == Guid.Empty)
        {
            return null;
        }

        var query = TrackQuery(album.Id);
        query.ItemIds = [id];
        query.Limit = 1;
        var items = library.GetItemList(query);
        ct.ThrowIfCancellationRequested();
        return items.Count == 1 && items[0] is Audio track && track.Id == id && IsMember(album, track) ? track : null;
    }

    internal string[] Roots(MusicAlbum album) => library.GetCollectionFolders(album)
        .OfType<CollectionFolder>()
        .SelectMany(folder => folder.PhysicalLocations)
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    internal string[] ArtworkRoots(MusicAlbum album) =>
        [.. Roots(album), album.GetInternalMetadataPath(), paths.InternalMetadataPath, paths.ImageCachePath];

    internal static string? ArtworkPath(MusicAlbum album) =>
        album.GetImageInfo(ImageType.Primary, 0) is { IsLocalFile: true } image ? image.Path : null;

    internal static string? Author(MusicAlbum album) => album.AlbumArtists is { Count: > 0 } artists
        ? string.Join(", ", artists.Where(artist => !string.IsNullOrWhiteSpace(artist)))
        : null;

    internal static (string Path, string ContentType)? AudioSource(Audio track)
    {
        if (track.IsShortcut || !track.IsFileProtocol || string.IsNullOrEmpty(track.Path))
        {
            return null;
        }

        var extension = Path.GetExtension(track.Path);
        bool mp3 = extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase);
        if (!mp3 && !extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".m4b", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var sources = track.GetMediaSources(enablePathSubstitution: false);
        if (sources.Count != 1 || sources[0] is not { Protocol: MediaProtocol.File, Type: MediaSourceType.Default,
                IsRemote: false, IsInfiniteStream: false, RequiresOpening: false } source
            || !string.IsNullOrEmpty(source.LiveStreamId) || !string.Equals(source.Path, track.Path, StringComparison.Ordinal)
            || !ContainerMatches(source.Container, mp3))
        {
            return null;
        }

        var foundAudio = false;
        foreach (var stream in source.MediaStreams)
        {
            if (stream.Type == MediaStreamType.Audio)
            {
                if (stream.IsExternal || !string.Equals(stream.Codec, mp3 ? "mp3" : "aac", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                foundAudio = true;
            }
        }

        return foundAudio ? (track.Path, mp3 ? "audio/mpeg" : "audio/mp4") : null;
    }

    private static bool ContainerMatches(string? container, bool mp3)
    {
        // FFprobe can report its full ISO BMFF family, including MOV and 3GP aliases.
        if (string.IsNullOrWhiteSpace(container))
        {
            return true; // The extension and a positively identified audio codec are still required.
        }

        foreach (var format in container.Split(',', StringSplitOptions.TrimEntries))
        {
            if (mp3 ? format.Equals("mp3", StringComparison.OrdinalIgnoreCase)
                : format.Equals("mp4", StringComparison.OrdinalIgnoreCase) || format.Equals("m4a", StringComparison.OrdinalIgnoreCase)
                    || format.Equals("m4b", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMember(MusicAlbum album, Audio track) =>
        track is { IsVirtualItem: false, ExtraType: null, SourceType: SourceType.Library } && track.AlbumEntity?.Id == album.Id;

    private static InternalItemsQuery TrackQuery(Guid albumId) => new()
    {
        AncestorIds = [albumId],
        IncludeItemTypes = [BaseItemKind.Audio],
        IsVirtualItem = false,
        GroupByPresentationUniqueKey = false
    };
}
