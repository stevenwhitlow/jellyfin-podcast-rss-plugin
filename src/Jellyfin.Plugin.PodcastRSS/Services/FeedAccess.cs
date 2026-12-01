using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.PodcastRSS;

internal static class FeedAccess
{
    public static FeedDefinition? Authorize(FeedSettings settings, string slug, QueryString query)
    {
        if (!settings.Enabled || !settings.Feeds.TryGetValue(slug, out var feed) || !feed.Enabled
            || !string.Equals(feed.Slug, slug, StringComparison.Ordinal))
        {
            return null;
        }

        var raw = query.Value.AsSpan();
        if (feed.AuthMode == "none")
        {
            return raw.IsEmpty && feed.Token is null ? feed : null;
        }

        if (feed.AuthMode != "token" || !IsCanonical(feed.Token.AsSpan())
            || !raw.StartsWith("?token=", StringComparison.Ordinal) || !IsCanonical(raw[7..]))
        {
            return null;
        }

        Span<byte> left = stackalloc byte[43];
        Span<byte> right = stackalloc byte[43];
        Encoding.ASCII.GetBytes(raw[7..], left);
        Encoding.ASCII.GetBytes(feed.Token.AsSpan(), right);
        return CryptographicOperations.FixedTimeEquals(left, right) ? feed : null;
    }

    private static bool IsCanonical(ReadOnlySpan<char> token) => token.Length == 43
        && !token.ContainsAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-".AsSpan())
        && "AEIMQUYcgkosw048".Contains(token[^1]);

    public static string Url(FeedSettings settings, FeedDefinition feed, string resource) =>
        $"{settings.PublicBaseUrl}/PodcastRSS/{feed.Slug}/{resource}"
        + (feed.AuthMode == "token" ? $"?token={feed.Token}" : string.Empty);
}
