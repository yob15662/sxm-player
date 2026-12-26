using Moq;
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

    [Fact]
    public async Task UpdateCutsFromStream_KeepsNewerCutsFromLiveUpdate_AndDoesNotResetAge()
    {
        var svc = Create();
        var older = new List<MetadataItem>
        {
            Cut("a", "A", "Song A", "2026-12-26T19:33:10.572Z", 1581),
            Cut("b", "B", "Song B", "2026-12-26T20:00:51.518Z", 4790),
        };
        // liveUpdate found a cut that started after tuneSource's (60 s behind) live time.
        var fresh = older.Concat(new[] { Cut("c", "C", "Song C", "2026-12-26T20:16:55.000Z", 300) }).ToList();
        svc.ReplaceCuts("ch", fresh);
        var refreshedAt = svc.CutsLastRefresh;
        Assert.NotNull(refreshedAt);

        // The next playlist poll re-tunes and hands back the stale list again.
        svc.UpdateCutsFromStream("ch", older);

        Assert.Equal(refreshedAt, svc.CutsLastRefresh);
        var c = Cut("c", "C", "Song C", "2026-12-26T20:16:55.000Z", 300);
        Assert.Equal("c", (await svc.GetNowPlaying("ch", c.StartTime.AddSeconds(5), false))?.id);
    }

    [Fact]
    public async Task UpdateCutsFromStream_AddsUnknownCuts_AndSeedMarksCutsStale()
    {
        var svc = Create();
        var a = Cut("a", "A", "Song A", "2026-12-26T19:33:10.572Z", 1581);
        svc.UpdateCutsFromStream("ch", new List<MetadataItem> { a });

        // Seeded from tuneSource only: older than the live edge, so a lookup must refresh.
        Assert.Equal(DateTimeOffset.MinValue, svc.CutsLastRefresh);

        var b = Cut("b", "B", "Song B", "2026-12-26T20:00:51.518Z", 4790);
        svc.UpdateCutsFromStream("ch", new List<MetadataItem> { b, a });

        Assert.Equal(DateTimeOffset.MinValue, svc.CutsLastRefresh);
        Assert.Equal("a", (await svc.GetNowPlaying("ch", a.StartTime.AddMinutes(1), false))?.id);
        Assert.Equal("b", (await svc.GetNowPlaying("ch", b.StartTime.AddMinutes(1), false))?.id);
    }

    [Fact]
    public void UpdateCutsFromStream_ReplacesCuts_WhenChannelChanges()
    {
        var svc = Create();
        svc.ReplaceCuts("ch1", new List<MetadataItem> { Cut("a", "A", "Song A", "2026-12-26T19:33:10.572Z", 100) });
        var before = svc.CutsLastRefresh;

        svc.UpdateCutsFromStream("ch2", new List<MetadataItem> { Cut("x", "X", "Song X", "2026-12-26T19:00:00.000Z", 100) });

        Assert.Equal(DateTimeOffset.MinValue, svc.CutsLastRefresh);
        Assert.NotEqual(before, svc.CutsLastRefresh);
    }

    [Fact]
    public void CutStartTime_IsTrueUtc_RegardlessOfMachineTimezone()
    {
        // From the 2026-12-26 capture (about 3:00 pm EST): the cut began at 20:00:51.518Z.
        var cut = Cut("a", "A", "Song A", "2026-12-26T20:00:51.518Z", 4790);
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 20, 0, 51, 518, TimeSpan.Zero), cut.StartTime);
    }

    [Fact]
    public void ProgramDateTime_IsTrueUtc_AndMatchesCutTimestamps()
    {
        var ps = new PlaylistService(NullLogger<PlaylistService>.Instance, Mock.Of<ICurrentChannelService>(), Mock.Of<IStreamTuner>(), Mock.Of<IStreamHttpClient>(), Mock.Of<INowPlayingProvider>(), new PlayerState());
        // Capture: first segment PDT 15:17:29.962Z is named 2026360/15/1729_961.aac (hour 15 UTC).
        ps.ExtractTimeMap(new[]
        {
            "#EXT-X-PROGRAM-DATE-TIME:2026-12-26T15:17:29.962Z",
            "#EXTINF:9.752380952,", "2026360/15/1729_961.aac",
            "#EXTINF:9.752380952,", "2026360/15/1739_714.aac",
        });
        var first = ps.StreamTimeMap["1729_961.aac"]!.Value;
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 15, 17, 29, 962, TimeSpan.Zero), first);
        Assert.Equal(first.AddSeconds(9.752380952), ps.StreamTimeMap["1739_714.aac"]!.Value);
        Assert.Equal(first, MetadataItem.ParseUtc("2026-12-26T15:17:29.962Z"));
    }}
