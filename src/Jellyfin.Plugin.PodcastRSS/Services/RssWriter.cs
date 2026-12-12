using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace Jellyfin.Plugin.PodcastRSS;

internal static class RssWriter
{
    private const string Itunes = "http://www.itunes.com/dtds/podcast-1.0.dtd";
    private const string Atom = "http://www.w3.org/2005/Atom";
    public const int MaxBytes = 8 * 1024 * 1024;

    public static (byte[] Bytes, string ETag, bool HasUndatedSerialTracks) Build(FeedSettings settings, FeedDefinition feed, PodcastAlbum album,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var self = FeedAccess.Url(settings, feed, "rss.xml");
        var hasUndatedSerialTracks = false;
        using var buffer = new BoundedXmlStream();
        using (var xml = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            xml.WriteStartDocument();
            xml.WriteStartElement("rss");
            xml.WriteAttributeString("version", "2.0");
            xml.WriteAttributeString("xmlns", "itunes", null, Itunes);
            xml.WriteAttributeString("xmlns", "atom", null, Atom);
            xml.WriteStartElement("channel");
            Text(xml, "title", Nonempty(feed.Title) ?? album.Title);
            Text(xml, "description", Nonempty(feed.Description) ?? Nonempty(album.Description) ?? album.Title);
            xml.WriteElementString("link", self);
            if (feed.Language is { } language)
            {
                xml.WriteElementString("language", language);
            }
            xml.WriteStartElement("atom", "link", Atom);
            xml.WriteAttributeString("href", self);
            xml.WriteAttributeString("rel", "self");
            xml.WriteAttributeString("type", "application/rss+xml");
            xml.WriteEndElement();
            if ((Nonempty(feed.Author) ?? Nonempty(album.Author)) is { } author)
            {
                PodcastText(xml, "author", author);
            }

            PodcastText(xml, "type", feed.Type);
            PodcastText(xml, "block", "Yes");
            if (album.HasArtwork)
            {
                PodcastAttribute(xml, "image", "href", FeedAccess.Url(settings, feed, "artwork"));
            }

            if (feed.Category is { } category)
            {
                PodcastAttribute(xml, "category", "text", category);
            }

            if (feed.Explicit is { } explicitFlag)
            {
                PodcastText(xml, "explicit", explicitFlag ? "Yes" : "No");
            }

            var serialDates = feed.DatePolicy == "track-order";
            var pairs = new HashSet<(int, int)>();
            var duplicatePairs = new HashSet<(int, int)>();
            var numbers = new HashSet<int>();
            var ambiguousNumbers = new HashSet<int>();
            foreach (var item in album.Episodes)
            {
                if (item.Track is > 0 and var track)
                {
                    var pair = (item.Disc ?? 1, track);
                    if (!pairs.Add(pair)) { duplicatePairs.Add(pair); }
                    if (!numbers.Add(track)) { ambiguousNumbers.Add(track); }
                }
            }

            var episodes = album.Episodes.Select(item => (Item: item, Date: serialDates
                ? SyntheticDate(item, feed.DateAnchor, duplicatePairs, now)
                : ValidDate(item.PremiereDate, now) ?? ValidDate(item.DateCreated, now)));
            var discOrder = (PodcastEpisode item) => item.Disc is > 0 ? item.Disc.Value : 1;
            var primary = serialDates ? episodes.OrderBy(e => discOrder(e.Item))
                : episodes.OrderByDescending(e => e.Date).ThenBy(e => discOrder(e.Item));
            foreach (var (item, date) in primary.ThenBy(e => e.Item.Track is > 0 ? e.Item.Track.Value : int.MaxValue)
                .ThenBy(e => e.Item.Title, StringComparer.Ordinal).ThenBy(e => e.Item.Id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                xml.WriteStartElement("item");
                Text(xml, "title", item.Title);
                Text(xml, "description", Nonempty(item.Description) ?? item.Title);
                xml.WriteStartElement("guid");
                xml.WriteAttributeString("isPermaLink", "false");
                xml.WriteString($"urn:jellyfin-podcast:{settings.InstanceId:N}:{album.Id:N}:{item.Id:N}");
                xml.WriteEndElement();
                if (date is { } published)
                {
                    xml.WriteElementString("pubDate", published.UtcDateTime.ToString("R", CultureInfo.InvariantCulture));
                }
                if (serialDates && date is null) { hasUndatedSerialTracks = true; }

                if (item.Track is > 0 and var number && !ambiguousNumbers.Contains(number))
                {
                    PodcastText(xml, "episode", XmlConvert.ToString(number));
                }

                if (item.RuntimeTicks is > 0 and var ticks)
                {
                    PodcastText(xml, "duration", XmlConvert.ToString(ticks / TimeSpan.TicksPerSecond));
                }

                xml.WriteStartElement("enclosure");
                xml.WriteAttributeString("url", FeedAccess.Url(settings, feed, $"audio/{item.Id:N}"));
                xml.WriteAttributeString("length", XmlConvert.ToString(item.Length));
                xml.WriteAttributeString("type", item.ContentType);
                xml.WriteEndElement();
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        var bytes = buffer.ToArray();
        return (bytes, $"\"{Convert.ToHexString(SHA256.HashData(bytes))}\"", hasUndatedSerialTracks);
    }

    private static DateTimeOffset? ValidDate(DateTimeOffset? date, DateTimeOffset now) =>
        date is { Year: >= 1900 } && date <= now ? date : null;

    private static DateTimeOffset? SyntheticDate(PodcastEpisode item, DateTimeOffset? anchor,
        HashSet<(int, int)> duplicatePairs, DateTimeOffset now)
    {
        if (anchor is null || item.Disc is not (> 0 and var disc) || item.Track is not (> 0 and < 1000 and var track)
            || duplicatePairs.Contains((disc, track)))
        {
            return null;
        }

        var minutes = (disc - 1L) * 1000 + track;
        return minutes <= (now - anchor.Value).TotalMinutes ? anchor.Value.AddMinutes(minutes) : null;
    }

    private static string? Nonempty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static void Text(XmlWriter xml, string name, string value) => xml.WriteElementString(name, XmlText(value));
    private static void PodcastText(XmlWriter xml, string name, string value) => xml.WriteElementString("itunes", name, Itunes, XmlText(value));

    private static void PodcastAttribute(XmlWriter xml, string name, string attribute, string value)
    {
        xml.WriteStartElement("itunes", name, Itunes);
        xml.WriteAttributeString(attribute, XmlText(value));
        xml.WriteEndElement();
    }

    private static string XmlText(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (i + 1 < value.Length && char.IsSurrogatePair(value, i)) { i++; }
            else if (!XmlConvert.IsXmlChar(value[i])) { return ReplaceInvalid(value, i); }
        }

        return value;
    }

    private static string ReplaceInvalid(string value, int start) => string.Create(value.Length, (value, start), (output, state) =>
    {
        state.value.AsSpan().CopyTo(output);
        for (var i = state.start; i < output.Length; i++)
        {
            if (i + 1 < output.Length && char.IsSurrogatePair(output[i], output[i + 1])) { i++; }
            else if (!XmlConvert.IsXmlChar(output[i])) { output[i] = '\uFFFD'; }
        }
    });

    private sealed class BoundedXmlStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > MaxBytes - Position) { throw new LibraryUnavailableException(FailureKind.FeedTooLarge); }
            base.Write(buffer, offset, count);
        }
    }
}
