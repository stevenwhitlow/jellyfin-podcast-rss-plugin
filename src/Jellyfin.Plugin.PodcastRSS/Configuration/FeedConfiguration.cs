using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PodcastRSS;

public sealed class ConfigurationException : Exception
{
    public ConfigurationException(string message, int statusCode = 400) : base(message) => StatusCode = statusCode;
    public int StatusCode { get; }
}

public sealed class FeedConfiguration
{
    private const int MaxBaseUrlLength = 2048;
    private static readonly FrozenSet<string> Categories = new[]
    {
        "Arts", "Business", "Comedy", "Education", "Fiction", "Government", "History", "Health & Fitness",
        "Kids & Family", "Leisure", "Music", "News", "Religion & Spirituality", "Science", "Society & Culture",
        "Sports", "Technology", "True Crime", "TV & Film"
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly object _sync = new();
    private readonly string _path;
    private readonly IXmlSerializer _serializer;
    private readonly AlbumReader _albums;
    private readonly ILogger _logger;
    private readonly Action<PluginConfiguration> _publish;
    private PluginConfiguration _stored;
    private FeedSettings _current;
    private readonly bool _startupFailed;

    public FeedConfiguration(string path, IXmlSerializer serializer, AlbumReader albums, ILogger logger, Action<PluginConfiguration> publish)
    {
        _path = path;
        _serializer = serializer;
        _albums = albums;
        _logger = logger;
        _publish = publish;
        try
        {
            using var input = OpenExisting(path);
            if (input is null)
            {
                _stored = new PluginConfiguration { SchemaVersion = 1, Revision = 0, InstanceId = Guid.NewGuid(), Feeds = [] };
                Persist(_stored, overwrite: false);
            }
            else
            {
                _stored = (PluginConfiguration)serializer.DeserializeFromStream(typeof(PluginConfiguration), input);
                ValidateStored(_stored);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Podcast RSS configuration could not be loaded ({ExceptionType}); delivery is disabled and the original file was preserved.", ex.GetType().Name);
            _stored = new PluginConfiguration { SchemaVersion = 1, Revision = 0, InstanceId = Guid.Empty, Feeds = [], StartupError = "Configuration could not be loaded; restore or repair the configuration file and restart." };
            _startupFailed = true;
        }

        _current = Snapshot(_stored);
        _publish(Clone(_stored));
    }

    private static FileStream? OpenExisting(string path)
    {
        try { return File.OpenRead(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public FeedSettings Current => Volatile.Read(ref _current);
    public event EventHandler<FeedSettings>? Changed;

    public void Update(PluginConfiguration input)
    {
        lock (_sync)
        {
            CheckRevision(input.Revision);
            if (input.Feeds is null || input.Feeds.Length > 1000) throw new ConfigurationException("A complete feed list is required (maximum 1000 feeds).");
            var previous = _stored.Feeds!.Select(f => f!).ToDictionary(f => f.FeedId!.Value);
            var seen = new HashSet<Guid>();
            var entries = new List<FeedConfigurationEntry>(input.Feeds.Length);
            foreach (var submitted in input.Feeds)
            {
                if (submitted is null) throw new ConfigurationException("Invalid feed.");
                FeedConfigurationEntry? old = null;
                if (submitted.FeedId is { } id)
                {
                    if (id == Guid.Empty || !seen.Add(id) || !previous.TryGetValue(id, out old)) throw new ConfigurationException("Unknown or duplicate feed ID.");
                }
                var entry = Copy(submitted);
                entry.FeedId = old?.FeedId ?? Guid.NewGuid();
                if (entry.AuthMode == "token") entry.Token = old?.AuthMode == "token" ? old.Token : NewToken();
                else entry.Token = null;
                if (entry.AuthMode == "none" && (old is null || old.AuthMode != "none" || (entry.Enabled && (!old.Enabled || (!_stored.Enabled && input.Enabled))) || old.AlbumId != entry.AlbumId) && !submitted.AcknowledgeNoAuth)
                    throw new ConfigurationException("Confirm the network exposure of the unauthenticated feed.");
                if ((old is null || old.AlbumId != entry.AlbumId) && !_albums.AlbumExists(entry.AlbumId))
                    throw new ConfigurationException("The selected album does not exist.");
                entries.Add(entry);
            }

            var baseUrl = input.PublicBaseUrl ?? string.Empty;
            // A slash-only value must not become an unset URL when the plugin is disabled.
            if (baseUrl.Length <= MaxBaseUrlLength && baseUrl.TrimEnd('/') is { Length: > 0 } normalized)
                baseUrl = normalized;
            var candidate = new PluginConfiguration { SchemaVersion = 1, Revision = checked(_stored.Revision!.Value + 1), InstanceId = _stored.InstanceId, Enabled = input.Enabled, PublicBaseUrl = baseUrl, AllowInsecureHttp = input.AllowInsecureHttp, RssCacheLifetimeSeconds = input.RssCacheLifetimeSeconds, MaxConcurrentStreams = input.MaxConcurrentStreams, Feeds = entries.ToArray() };
            ValidateStored(candidate);
            Commit(candidate);
        }
    }

    public void Rotate(string slug, long? revision)
    {
        lock (_sync)
        {
            CheckRevision(revision);
            var candidate = Clone(_stored);
            var feed = candidate.Feeds!.FirstOrDefault(f => f is not null && string.Equals(f.Slug, slug, StringComparison.OrdinalIgnoreCase));
            if (feed is null) throw new ConfigurationException("Feed not found.", 404);
            if (feed.AuthMode != "token") throw new ConfigurationException("Only token feeds can be rotated.");
            feed.Token = NewToken();
            candidate.Revision = checked(candidate.Revision!.Value + 1);
            Commit(candidate);
        }
    }

    private void CheckRevision(long? revision)
    {
        if (_startupFailed) throw new ConfigurationException("Configuration is unavailable; restore or repair it and restart.", 503);
        if (revision is null) throw new ConfigurationException("A revision is required.");
        if (revision != _stored.Revision) throw new ConfigurationException("Settings have changed; reload and try again.", 409);
    }

    private void Commit(PluginConfiguration candidate)
    {
        try { Persist(candidate); }
        catch (Exception ex)
        {
            _logger.LogError("Podcast RSS configuration could not be saved ({ExceptionType}).", ex.GetType().Name);
            throw new ConfigurationException("Configuration could not be saved.", 500);
        }
        _stored = candidate;
        var snapshot = Snapshot(candidate);
        _publish(Clone(candidate));
        Volatile.Write(ref _current, snapshot);
        try { Changed?.Invoke(this, snapshot); }
        catch (Exception ex) { _logger.LogWarning("Podcast RSS configuration change notification failed ({ExceptionType}).", ex.GetType().Name); }
        _logger.LogInformation("Podcast RSS committed configuration revision {Revision}.", candidate.Revision);
    }

    private void Persist(PluginConfiguration candidate, bool overwrite = true)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".podcastrss-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
            using (var file = new FileStream(temp, options))
            {
                _serializer.SerializeToStream(candidate, file);
                file.Flush(true);
            }
            File.Move(temp, _path, overwrite);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static void ValidateStored(PluginConfiguration c)
    {
        if (c.SchemaVersion != 1 || c.Revision is null or < 0 || c.InstanceId == Guid.Empty || c.Feeds is null || c.Feeds.Length > 1000) throw new ConfigurationException("Invalid configuration schema.");
        if (c.RssCacheLifetimeSeconds is < 1 or > 2592000 || c.MaxConcurrentStreams is < 1 or > 128) throw new ConfigurationException("Invalid cache or stream limit.");
        if (!string.IsNullOrEmpty(c.PublicBaseUrl) || c.Enabled)
        {
            if (!ValidBaseUrl(c.PublicBaseUrl, out var url))
                throw new ConfigurationException("External base URL must be an absolute HTTP or HTTPS URL with a normalized path.");
            if (url.Scheme == Uri.UriSchemeHttp && !url.IsLoopback && !c.AllowInsecureHttp)
                throw new ConfigurationException("Use HTTPS for the external base URL or enable Allow insecure HTTP. Loopback HTTP is allowed for development.");
        }
        var slugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<Guid>();
        var albums = new HashSet<Guid>();
        foreach (var f in c.Feeds)
        {
            if (f is null || f.FeedId is null || f.FeedId == Guid.Empty || !ids.Add(f.FeedId.Value) || f.AlbumId == Guid.Empty || !albums.Add(f.AlbumId) || f.Slug is null || !Regex.IsMatch(f.Slug, "^[a-z0-9][a-z0-9-]{0,63}\\z", RegexOptions.CultureInvariant) || f.Slug is "admin" or "audio" or "artwork" || !slugs.Add(f.Slug)) throw new ConfigurationException("Invalid or duplicate feed, slug, or album.");
            if (f.AuthMode is not ("token" or "none") || (f.AuthMode == "token" ? !ValidToken(f.Token) : f.Token is not null)) throw new ConfigurationException("Invalid feed authentication.");
            if (f.Type is not ("episodic" or "serial") || f.DatePolicy is not ("metadata" or "track-order")) throw new ConfigurationException("Invalid feed type or date policy.");
            if (f.DateAnchor is { } anchor && anchor > DateTimeOffset.UtcNow || f.DatePolicy == "track-order" && f.DateAnchor is null) throw new ConfigurationException("Track-order feeds require a fixed past date anchor.");
            if (f.Language is { } language && (language.Length > 35 || !Regex.IsMatch(language, "^[A-Za-z]{2,8}(-[A-Za-z0-9]{1,8})*\\z", RegexOptions.CultureInvariant))) throw new ConfigurationException("Use a language tag such as en-CA, or leave Language blank.");
            if (!Text(f.Title, 300) || !Text(f.Description, 10000) || !Text(f.Author, 300)) throw new ConfigurationException("Invalid feed metadata.");
            if (f.Category is not null && !Categories.Contains(f.Category)) throw new ConfigurationException("Use an Apple Podcasts top-level category, such as History, or leave it blank.");
        }
    }

    private static bool Text(string? value, int max)
    {
        if (value is null) { return true; }
        if (value.Length > max) { return false; }
        try { XmlConvert.VerifyXmlChars(value); return true; }
        catch (XmlException) { return false; }
    }
    private static bool ValidBaseUrl(string? s, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? url)
    {
        url = null;
        if (string.IsNullOrEmpty(s) || s.Length > MaxBaseUrlLength || s.EndsWith('/') || s.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))
            || s.Contains('\\') || s.Contains('?') || s.Contains('#')
            || !(s.StartsWith("https://", StringComparison.Ordinal) || s.StartsWith("http://", StringComparison.Ordinal))
            || !Uri.TryCreate(s, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host)
            || !string.IsNullOrEmpty(u.UserInfo) || u.Authority.Contains('@') || s.AsSpan(s.IndexOf("://", StringComparison.Ordinal) + 3).Contains('@')
            || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp)) return false;
        var pathStart = s.IndexOf('/', s.IndexOf("://", StringComparison.Ordinal) + 3);
        if (pathStart >= 0)
        {
            var path = s[pathStart..];
            if (path.Contains("//", StringComparison.Ordinal) || path.Split('/').Any(p => Uri.UnescapeDataString(p) is "." or "..") || path.Contains('%')) return false;
        }
        url = u;
        return true;
    }
    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static bool ValidToken(string? token)
    {
        if (token is null || !Regex.IsMatch(token, "^[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant)) return false;
        try { return Convert.ToBase64String(Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "=")).TrimEnd('=').Replace('+', '-').Replace('/', '_') == token; }
        catch (FormatException) { return false; }
    }
    private static FeedConfigurationEntry Copy(FeedConfigurationEntry f) => new() { FeedId = f.FeedId, Slug = f.Slug, AlbumId = f.AlbumId, Enabled = f.Enabled, AuthMode = f.AuthMode, Token = f.Token, Type = f.Type, Language = string.IsNullOrWhiteSpace(f.Language) ? null : f.Language, DatePolicy = f.DatePolicy, DateAnchor = f.DateAnchor, Explicit = f.Explicit, Category = f.Category, Title = f.Title, Description = f.Description, Author = f.Author };
    private static PluginConfiguration Clone(PluginConfiguration c) => new() { SchemaVersion = c.SchemaVersion, Revision = c.Revision, InstanceId = c.InstanceId, Enabled = c.Enabled, PublicBaseUrl = c.PublicBaseUrl, AllowInsecureHttp = c.AllowInsecureHttp, RssCacheLifetimeSeconds = c.RssCacheLifetimeSeconds, MaxConcurrentStreams = c.MaxConcurrentStreams, Feeds = c.Feeds?.Select(f => f is null ? null : Copy(f)).ToArray(), StartupError = c.StartupError };
    private static FeedSettings Snapshot(PluginConfiguration c) => new(c.Revision!.Value, c.InstanceId, c.Enabled, c.PublicBaseUrl, c.RssCacheLifetimeSeconds, c.MaxConcurrentStreams, c.Feeds!.Select(f => f!).ToFrozenDictionary(f => f.Slug!, f => new FeedDefinition(f.FeedId!.Value, f.Slug!, f.AlbumId, f.Enabled, f.AuthMode!, f.Token, f.Type!, f.Language, f.DatePolicy!, f.DateAnchor, f.Explicit, f.Category, f.Title, f.Description, f.Author), StringComparer.OrdinalIgnoreCase));
}
