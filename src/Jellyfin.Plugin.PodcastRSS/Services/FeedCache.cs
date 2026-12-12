namespace Jellyfin.Plugin.PodcastRSS;

public sealed class FeedCache(TimeProvider clock, LibraryEventInvalidator events)
{
    private const int MaxCacheBytes = 32 * 1024 * 1024;
    private readonly Lock _lock = new();
    private readonly Dictionary<Guid, Slot> _slots = [];
    private long _revision = -1;
    private int _bytes;

    public void Advance(long revision)
    {
        lock (_lock)
        {
            AdvanceLocked(revision);
        }
    }

    private void AdvanceLocked(long revision)
    {
        if (revision > _revision)
        {
            // In-flight callers retain their old slots until they release their gates.
            _slots.Clear();
            _bytes = 0;
            _revision = revision;
        }
    }

    internal Slot? GetSlot(FeedSettings settings, FeedDefinition feed)
    {
        lock (_lock)
        {
            AdvanceLocked(settings.Revision);
            if (_revision != settings.Revision) { return null; }
            if (!_slots.TryGetValue(feed.Id, out var slot)) { _slots.Add(feed.Id, slot = new Slot()); }
            return slot;
        }
    }

    internal Entry? Find(Slot slot, FeedSettings settings)
    {
        lock (_lock)
        {
            if (_revision != settings.Revision || slot.Value is not { } entry) { return null; }
            if (IsCurrent(entry, settings)) { return entry; }
            slot.Reason = entry.Generation != events.Generation ? RebuildReason.LibraryChanged : RebuildReason.Expired;
            _bytes -= entry.Bytes.Length;
            slot.Value = null;
            return null;
        }
    }

    internal bool IsCurrent(Entry entry, FeedSettings settings) => entry.Generation == events.Generation
        && clock.GetElapsedTime(entry.CreatedAt) < TimeSpan.FromSeconds(settings.RssCacheLifetimeSeconds);

    internal Entry? Publish(Slot slot, FeedSettings settings, byte[] bytes, string tag, long generation)
    {
        lock (_lock)
        {
            if (_revision != settings.Revision || generation != events.Generation) { return null; }
            if (slot.Value is { } previous) { _bytes -= previous.Bytes.Length; }
            while (_bytes + bytes.Length > MaxCacheBytes)
            {
                Slot? oldest = null;
                foreach (var candidate in _slots.Values)
                {
                    if (candidate != slot && candidate.Value is { } value && (oldest is null || value.CreatedAt < oldest.Value!.CreatedAt))
                    {
                        oldest = candidate;
                    }
                }

                if (oldest is null) { return null; }
                _bytes -= oldest.Value!.Bytes.Length;
                oldest.Value = null;
                oldest.Reason = RebuildReason.NotCached;
            }

            _bytes += bytes.Length;
            // Generation and revision guard the build; only reuse time counts against the TTL.
            return slot.Value = new Entry(bytes, tag, generation, clock.GetTimestamp());
        }
    }

    internal sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Entry? Value { get; set; }
        public RebuildReason Reason { get; set; }
    }

    internal sealed record Entry(byte[] Bytes, string ETag, long Generation, long CreatedAt);
}
