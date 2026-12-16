using Microsoft.Extensions.Logging.Abstractions;
namespace SXMPlayer.Tests;
public class MetadataServiceNowPlayingTests
{
    private static MetadataService Create()
    {
        var session = new APISession("https://example.com", NullLoggerFactory.Instance, Path.GetTempPath(), "user", "pass");
        var cts = new CancellationTokenSource();
        var sxm = new SxmSessionService(session, NullLogger<SxmSessionService>.Instance, cts, null);
        return new MetadataService(NullLogger<MetadataService>.Instance, session, sxm,
            Path.Combine(Path.GetTempPath(), $"currentChannel.{Guid.NewGuid()}.json"), cts.Token);
    }
    private static MetadataItem Cut(string id, string artist, string name, string start, double seconds)
        => new() { Id = id, ArtistName = artist, Name = name, Timestamp = start, Duration = seconds * 1000 };
    [Fact]
    public async Task GetNowPlaying_ChangesTrackAsTimeAdvances_AndPrefersNewerCutInOverlap()
    {
        var svc = Create();
        // Mirrors the overlap/ordering of items returned by tuneSource (oldest first, ~10s overlaps).
        svc.UpdateCutsFromStream("ch", new List<MetadataItem>
        {
            Cut("a", "A", "Song A", "2026-12-16T09:56:29.103Z", 1655),
            Cut("b", "B", "Song B", "2026-12-16T10:23:54.475Z", 25),
            Cut("c", "C", "Song C", "2026-12-16T10:24:17.000Z", 419),
        });
        var a = Cut("a", "A", "Song A", "2026-12-16T09:56:29.103Z", 1655);
        var b = Cut("b", "B", "Song B", "2026-12-16T10:23:54.475Z", 25);
        var c = Cut("c", "C", "Song C", "2026-12-16T10:24:17.000Z", 419);
        Assert.Equal("a", (await svc.GetNowPlaying("ch", a.StartTime.AddMinutes(10), false))?.id);
        // Inside the overlap between A's end and B's start the newer cut wins.
        Assert.Equal("b", (await svc.GetNowPlaying("ch", b.StartTime.AddSeconds(2), false))?.id);
        Assert.Equal("b", (await svc.GetNowPlaying("ch", b.StartTime.AddSeconds(20), false))?.id);
        Assert.Equal("c", (await svc.GetNowPlaying("ch", c.StartTime.AddSeconds(1), false))?.id);
        Assert.Equal("c", (await svc.GetNowPlaying("ch", c.StartTime.AddMinutes(5), false))?.id);
    }
}
