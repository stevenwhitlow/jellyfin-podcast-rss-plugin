using Xunit;

namespace Jellyfin.Plugin.PodcastRSS.Tests;

public sealed class MediaFileTests
{
    [Fact]
    public void OpenUsesTheAuthorizedRegularFileNotASiblingOrLink()
    {
        var temp = OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
        var parent = Directory.CreateDirectory(Path.Combine(temp, "podcast-file-" + Guid.NewGuid().ToString("N")));
        try
        {
            var root = parent.CreateSubdirectory("music").FullName;
            var sibling = parent.CreateSubdirectory("music-backup").FullName;
            var inside = Path.Combine(root, "inside.mp3");
            var outside = Path.Combine(sibling, "outside.mp3");
            File.WriteAllBytes(inside, [10, 11, 12]);
            File.WriteAllBytes(outside, [99]);
            var files = new MediaFileService();
            var media = Assert.IsType<OpenMedia>(files.Open(inside, [root], "audio/mpeg", artwork: false));
            using (media.Stream)
            {
                Assert.Equal(3, media.Stream.Length);
                Assert.Equal(10, media.Stream.ReadByte());
            }

            Assert.Null(files.Open(outside, [root], "audio/mpeg", artwork: false));
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                var link = Path.Combine(root, "link.mp3");
                File.CreateSymbolicLink(link, outside);
                Assert.Null(files.Open(link, [root], "audio/mpeg", artwork: false));
                var linkedFolder = Path.Combine(root, "linked-folder");
                Directory.CreateSymbolicLink(linkedFolder, sibling);
                Assert.Null(files.Open(Path.Combine(linkedFolder, "outside.mp3"), [root], "audio/mpeg", artwork: false));
            }
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }

    [Fact]
    public void OpenSeparatesStorageFailuresFromIneligibleSources()
    {
        var temp = OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
        var parent = Directory.CreateDirectory(Path.Combine(temp, "podcast-file-" + Guid.NewGuid().ToString("N")));
        try
        {
            var root = parent.CreateSubdirectory("music").FullName;
            var files = new MediaFileService();

            Assert.Null(files.Open(Path.Combine(root, "missing.mp3"), [root], "audio/mpeg", artwork: false, out var missing));
            Assert.Equal(OpenOutcome.StorageFailure, missing);

            var empty = Path.Combine(root, "empty.mp3");
            File.WriteAllBytes(empty, []);
            Assert.Null(files.Open(empty, [root], "audio/mpeg", artwork: false, out var emptyOutcome));
            Assert.Equal(OpenOutcome.Ineligible, emptyOutcome);

            var outside = Path.Combine(parent.FullName, "outside.mp3");
            File.WriteAllBytes(outside, [99]);
            Assert.Null(files.Open(outside, [root], "audio/mpeg", artwork: false, out var outsideOutcome));
            Assert.Equal(OpenOutcome.Ineligible, outsideOutcome);

            var notImage = Path.Combine(root, "cover.png");
            File.WriteAllBytes(notImage, [1, 2, 3]);
            Assert.Null(files.Open(notImage, [root], null, artwork: true, out var artworkOutcome));
            Assert.Equal(OpenOutcome.Ineligible, artworkOutcome);

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                var link = Path.Combine(root, "link.mp3");
                File.CreateSymbolicLink(link, outside);
                Assert.Null(files.Open(link, [root], "audio/mpeg", artwork: false, out var linkOutcome));
                Assert.Equal(OpenOutcome.Ineligible, linkOutcome);
            }

            var inside = Path.Combine(root, "inside.mp3");
            File.WriteAllBytes(inside, [10, 11, 12]);
            var media = Assert.IsType<OpenMedia>(files.Open(inside, [root], "audio/mpeg", artwork: false, out var opened));
            Assert.Equal(OpenOutcome.Opened, opened);
            using (media.Stream)
            {
                Assert.Equal(3, media.Stream.Length);
            }
        }
        finally
        {
            parent.Delete(recursive: true);
        }
    }
}
