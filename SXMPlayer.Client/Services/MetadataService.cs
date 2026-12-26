using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;

namespace SXMPlayer;

/// <summary>
/// Service responsible for managing now playing information and metadata from SiriusXM streams.
/// </summary>
public class MetadataService : IDisposable, ICurrentChannelService, INowPlayingProvider
{
    private readonly ILogger<MetadataService> logger;
    private readonly APISession session;
    private readonly SxmSessionService sxmSessionService;
    private IStreamTimeMap? _streamTimeMap;
    private readonly CancellationToken cancellationToken;
    private readonly string currentChannelFile;

    // Now playing state
    private NowPlayingData? _nowPlaying;
    private Action<NowPlayingData>? _nowPlayingListener;
    private ChannelItemData? _currentChannel;
    private List<ChannelItemData>? _allChannels;
    private DateTimeOffset? _audioOriginalTS;
    private DateTimeOffset? _currentSelectionTS;
    private DateTimeOffset? _lastNowPlayingListenersUpdate;

    // Cuts management
    private List<MetadataItem>? allCutsCurrentChannel;
    private string? allCutsChannelInfo;
    private DateTimeOffset? _allCutsLastRefresh;
    private readonly object _allCutsLock = new object();
    private int cutsRefreshed;

    // Live now playing tracking
    private DateTimeOffset? liveNowPlayingExpiry;

    // Timeout monitoring
    private Task? timeoutMonitorTask;

    public MetadataService(
        ILogger<MetadataService> logger,
        APISession session,
        SxmSessionService sxmSessionService,
        string currentChannelFile,
        CancellationToken cancellationToken)
    {
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.sxmSessionService = sxmSessionService ?? throw new ArgumentNullException(nameof(sxmSessionService));
        this.currentChannelFile = currentChannelFile ?? throw new ArgumentNullException(nameof(currentChannelFile));
        this.cancellationToken = cancellationToken;
    }

    /// <summary>
    /// Wires the read-only stream time map (implemented by <see cref="PlaylistService"/>) after
    /// both singletons exist. Called once by the composition root as the final wiring step; the
    /// null guard catches a mis-ordered composition root at startup.
    /// </summary>
    public void SetStreamTimeMap(IStreamTimeMap streamTimeMap)
    {
        _streamTimeMap = streamTimeMap ?? throw new ArgumentNullException(nameof(streamTimeMap));
    }

    /// <summary>
    /// Gets the current now playing information.
    /// </summary>
    public virtual NowPlayingData? GetNowPlaying() => _nowPlaying;

    /// <summary>
    /// Gets the audio timestamp from the current segment.
    /// </summary>
    public DateTimeOffset? AudioOriginalTimestamp => _audioOriginalTS;

    public virtual DateTimeOffset? GetAudioOriginalTimestamp() => _audioOriginalTS;

    /// <summary>
    /// Registers a listener to be notified when now playing information changes.
    /// </summary>
    public void RegisterNowPlayingListener(Action<NowPlayingData> listener)
    {
        _nowPlayingListener = listener;
    }

    /// <summary>
    /// Starts the timeout handler that monitors for inactive segments.
    /// </summary>
    public void StartTimeoutHandler()
    {
        if (timeoutMonitorTask is not null)
        {
            return;
        }

        timeoutMonitorTask = Task.Factory.StartNew(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                if (!cancellationToken.IsCancellationRequested)
                {
                    if (_currentSelectionTS != null && DateTimeOffset.Now - _currentSelectionTS > TimeSpan.FromSeconds(120))
                    {
                        sxmSessionService.MarkInactivityStart(DateTimeOffset.Now);
                        _nowPlaying = new NowPlayingData("-", "-", "-", null);
                        _nowPlayingListener?.Invoke(_nowPlaying);
                        logger.LogInformation($"Timeout detected for segments");
                        _currentSelectionTS = null;
                    }
                }
            }
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    /// Refreshes the metadata cuts for a specific channel.
    /// </summary>
    private async Task RefreshAllCuts(string channel)
    {
        var ts = DateTimeOffset.Now;
        var start = ts.AddMinutes(-10).AddHours(-3);
        var end = ts.AddMinutes(1);
        
        var liveUpdateData = await session.apiClient.LiveUpdateAsync(new()
        {
            ChannelId = channel,
            StartTimestamp = FormatToISO8601(start),
            EndTimestamp = FormatToISO8601(end)
        });
        
        ReplaceCuts(channel, liveUpdateData?.Items?.ToList());
    }

    /// <summary>
    /// Stores the result of a liveUpdate call as the authoritative, freshly fetched cut list.
    /// A failed call (null items) keeps the existing cuts and their age, so the next lookup retries.
    /// </summary>
    internal void ReplaceCuts(string channel, List<MetadataItem>? items)
    {
        if (items is null)
        {
            return;
        }
        lock (_allCutsLock)
        {
            allCutsChannelInfo = channel;
            allCutsCurrentChannel = items;
            _allCutsLastRefresh = DateTimeOffset.Now;
        }
    }

    /// <summary>When the cut list was last fetched from liveUpdate (null if never, MinValue if only seeded).</summary>
    internal DateTimeOffset? CutsLastRefresh
    {
        get { lock (_allCutsLock) { return _allCutsLastRefresh; } }
    }

    private string FormatToISO8601(DateTimeOffset dateTime)
    {
        return dateTime.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
    }

    /// <summary>
    /// How old the cached cuts may get before they are re-fetched. Cuts are looked up once per
    /// segment (about every 10 s), so this bounds how long a new track can go unnoticed at the
    /// live edge: a segment past the last known cut resolves to the previous track until a refresh.
    /// </summary>
    internal static readonly TimeSpan CutsStaleAfter = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Gets now playing information for a specific channel and timestamp.
    /// </summary>
    public async Task<(string artist, string title, string? id)?> GetNowPlaying(
        string channelId,
        DateTimeOffset? ts,
        bool tryRefresh = true)
    {
        List<MetadataItem>? currentCuts;
        string? cutsChannel;
        DateTimeOffset? cutsAge;
        lock (_allCutsLock)
        {
            currentCuts = allCutsCurrentChannel;
            cutsChannel = allCutsChannelInfo;
            cutsAge = _allCutsLastRefresh;
        }

        // Invalidate cuts if they belong to a different channel
        bool channelMismatch = currentCuts is not null && cutsChannel != channelId;
        // Proactively refresh if cuts are older than CutsStaleAfter to keep metadata current
        bool isStale = currentCuts is not null && cutsAge is not null
            && DateTimeOffset.Now - cutsAge.Value > CutsStaleAfter;

        if (channelMismatch || isStale)
        {
            if (tryRefresh)
            {
                if (channelMismatch)
                {
                    logger.LogInformation("Cuts channel mismatch (have={HaveChannel}, need={NeedChannel}) - refreshing", cutsChannel, channelId);
                    cutsRefreshed = 0; // Reset counter on channel change
                }
                else
                {
                    logger.LogDebug("Cuts data is stale ({Age:F0}s old) - refreshing", (DateTimeOffset.Now - cutsAge!.Value).TotalSeconds);
                }
                await RefreshAllCuts(channelId);
                cutsRefreshed++;
                return await GetNowPlaying(channelId, ts, false);
            }
            // Already tried refresh, fall through with whatever we have
            lock (_allCutsLock)
            {
                currentCuts = allCutsCurrentChannel;
            }
        }

        if (ts is null || currentCuts is null)
        {
            if (currentCuts is null && tryRefresh)
            {
                await RefreshAllCuts(channelId);
                cutsRefreshed++;
                return await GetNowPlaying(channelId, ts, false);
            }
            var channelInfo = (await GetChannelsAsync()).First(c => c.Entity.Id == channelId);
            logger.LogWarning($"no cuts or no current channel - channel={channelId} ts={ts}");
            return (channelInfo.Entity.ChannelName ?? "-", channelInfo.Entity.Texts?.Description?.Default ?? "-", null);
        }

        var utcTime = ts.Value.ToUniversalTime();
        // Cuts overlap by a few seconds around transitions and are ordered oldest first, so pick the
        // most recently started cut. Taking the first match keeps showing the previous (or oldest) track.
        var current = currentCuts
            .Where(ct => ct.StartTime <= utcTime && ct.EndTime.AddSeconds(1) >= utcTime)
            .OrderByDescending(ct => ct.StartTime)
            .FirstOrDefault();
        if (current is null)
            current = currentCuts
                .Where(ct => ct.StartTime <= utcTime)
                .OrderByDescending(ct => ct.StartTime)
                .FirstOrDefault();
        
        if (current is null && tryRefresh)
        {
            logger.LogInformation($"Now playing not found in cuts - refreshing cuts - channel={channelId} ts={ts?.ToLocalTime()}");
            if (cutsRefreshed >= 2)
            {
                logger.LogWarning($"Too many cuts refreshes - giving up - channel={channelId} ts={ts?.ToLocalTime()}");
                var channelInfo = (await GetChannelsAsync()).First(c => c.Entity.Id == channelId);
                return (channelInfo.Entity.ChannelName ?? "-", channelInfo.Entity.Texts?.Description?.Default ?? "-", null);
            }
            await RefreshAllCuts(channelId);
            cutsRefreshed++;
            return await GetNowPlaying(channelId, ts, false);
        }
        
        cutsRefreshed = 0;
        
        if (current is null && utcTime <= liveNowPlayingExpiry?.ToUniversalTime())
        {
            current = currentCuts.FirstOrDefault(ct => ct.StartTime == ct.EndTime);
        }

        if (current is null)
        {
            current = currentCuts.FirstOrDefault(ct => ct.StartTime == ct.EndTime);
            if (current is not null && ts is not null)
            {
                liveNowPlayingExpiry = current?.EndTime.AddSeconds((ts.Value - current.EndTime).TotalSeconds + 30);
            }
        }
        else
        {
            liveNowPlayingExpiry = null;
        }

        var lastCut = currentCuts.OrderByDescending(e => e.EndTime).FirstOrDefault();
        var firstCut = currentCuts.OrderBy(e => e.StartTime).FirstOrDefault();

        
        if (utcTime >= lastCut?.EndTime)
        {
            current = lastCut;
        }

        if (current != null)
        {
            return (current?.ArtistName ?? "-", current?.Name ?? "-", current?.Id);
        }
        else
        {
            var channelInfo = (await GetChannelsAsync()).First(c => c.Entity.Id == channelId);
            logger.LogWarning($"Invalid now playing data - channel={channelId} ts={ts?.ToLocalTime()} - first={firstCut?.StartTime.ToLocalTime()} - last={lastCut?.StartTime.ToLocalTime()}");
            return (channelInfo.Entity.ChannelName ?? "-", channelInfo.Entity.Texts?.Description?.Default ?? "-", null);
        }
    }

    /// <summary>
    /// Sets now playing information from an HLS segment.
    /// </summary>
    public async Task SetNowPlayingFromSegment(
        SXMSegment segment,
        bool retry = true)
    {
        var channels = await GetChannelsAsync();
        var prevNowPlaying = _nowPlaying;

        if (_streamTimeMap is null)
        {
            logger.LogDebug("Stream time map not wired yet; skipping now-playing update for segment {Segment}", segment.segment);
            _audioOriginalTS = null;
            _nowPlaying = null;
            return;
        }

        // Build the new value locally and publish it once. Clearing _nowPlaying up front left a
        // window (spanning the network calls below) in which ICY blocks saw "no metadata" and the
        // builder dropped its cached title.
        DateTimeOffset? newAudioTs = null;
        NowPlayingData? newNowPlaying = null;

        if (_streamTimeMap.StreamTimeMap.TryGetValue(segment.segment, out var audioTS))
        {
            newAudioTs = audioTS;
            var trackInfo = await GetNowPlaying(segment.stream.channel, audioTS);
            var channelName = channels.FirstOrDefault(s => s.Entity.Id == segment.stream.channel);
            
            if (trackInfo != null && channelName != null)
            {
                newNowPlaying = new NowPlayingData(channelName.Entity.ChannelName ?? "-", trackInfo.Value.artist, trackInfo.Value.title, trackInfo.Value.id);
            }
            else if (channelName != null)
            {
                newNowPlaying = new NowPlayingData(channelName.Entity.ChannelName ?? "-", "-", "-", null);
            }
        }
        else
        {
            if (retry)
            {
                await RefreshAllCuts(segment.stream.channel);
                await SetNowPlayingFromSegment(segment, false);
                return;
            }
            logger.LogWarning($"Cannot find {segment.segment} in playlistMap");
            newNowPlaying = new NowPlayingData("?", "?", "?", null);
        }

        _audioOriginalTS = newAudioTs;
        _nowPlaying = newNowPlaying;
        
        if (_nowPlaying != prevNowPlaying || _lastNowPlayingListenersUpdate is null)
        {
            _nowPlayingListener?.Invoke(_nowPlaying!);
            _lastNowPlayingListenersUpdate = DateTimeOffset.Now;
        }
        else if (_nowPlaying != null && _lastNowPlayingListenersUpdate < DateTimeOffset.Now.AddSeconds(-30))
        {
            // Re-notify listeners periodically even if the track hasn't changed,
            // so clients that joined mid-song or missed an update stay current.
            _nowPlayingListener?.Invoke(_nowPlaying);
            _lastNowPlayingListenersUpdate = DateTimeOffset.Now;
        }
        
        _currentSelectionTS = DateTimeOffset.Now;
    }

    /// <summary>
    /// Seeds or merges cuts from the tuneSource response (for linear channels).
    /// </summary>
    /// <remarks>
    /// The tuneSource <c>live</c> time runs about 60 s behind the wall clock, so its item list lacks
    /// any cut that started in the last minute, while the HLS playlist already holds audio from
    /// that period (the live edge is only ~16 s behind). tuneSource is called on every playlist
    /// poll, so it must neither discard newer cuts fetched by liveUpdate nor reset the cut age.
    /// Otherwise the staleness refresh never fires and a new track shows up ~45 s late. The SiriusXM
    /// web player does the same: it seeds from tuneSource and then merges liveUpdate results by id.
    /// </remarks>
    public void UpdateCutsFromStream(string channelId, List<MetadataItem>? items)
    {
        if (items is null)
        {
            return;
        }
        lock (_allCutsLock)
        {
            if (allCutsCurrentChannel is null || allCutsChannelInfo != channelId)
            {
                allCutsChannelInfo = channelId;
                allCutsCurrentChannel = items;
                // Seeded data is already behind the live edge: mark it stale so the next lookup
                // calls liveUpdate.
                _allCutsLastRefresh = DateTimeOffset.MinValue;
            }
            else
            {
                var known = allCutsCurrentChannel.Select(c => c.Id).ToHashSet();
                var added = items.Where(c => !known.Contains(c.Id)).ToList();
                if (added.Count > 0)
                {
                    allCutsCurrentChannel = allCutsCurrentChannel.Concat(added).OrderBy(c => c.StartTime).ToList();
                }
            }
        }
        cutsRefreshed = 0;
    }

public async Task<List<ChannelItemData>> GetChannelsAsync()
    {
        if (_allChannels != null)
        {
            return _allChannels;
        }

        await sxmSessionService.LoginIfNecessary(nameof(GetChannelsAsync));
        var container = await session.apiClient.AllChannelsAsync(
            "3JoBfOCIwo6FmTpzM1S2H7",
            "false",
            "curated-grouping",
            "403ab6a5-d3c9-4c2a-a722-a94a6a5fd056",
            "0",
            "1000",
            "small_list",
            session.GetKey());

        _allChannels = container?.Container?.Sets?.First()?.Items?.ToList();
        if (_allChannels is null)
        {
            logger.LogError("No channels found");
            return new List<ChannelItemData>();
        }

        return _allChannels;
    }

    public virtual ChannelItemData? GetCurrentChannel() => _currentChannel;

    public async Task<ChannelItemData?> GetCurrentChannelAsync()
    {
        if (_currentChannel == null)
        {
            _currentChannel = await Tools.ReadJsonFile<ChannelItemData>(currentChannelFile, logger);
        }

        return _currentChannel;
    }

    public async Task<(ChannelItemData channel, bool hasChanged)> SetCurrentChannelCore(string channelId)
    {
        var hasChanged = _currentChannel?.Entity.Id != channelId;

        var allChannels = await GetChannelsAsync();
        _currentChannel = allChannels.FirstOrDefault(c => c.Entity.Id == channelId);
        await Tools.WriteObject(_currentChannel, currentChannelFile, logger);

        if (_currentChannel is null)
        {
            throw new InvalidOperationException($"Channel {channelId} not found");
        }

        return (_currentChannel, hasChanged);
    }

    /// <summary>
    /// Single raise site for <see cref="ChannelChanged"/>. Sets the current channel and, when it
    /// actually changed, raises the event (awaited sequentially so the sole subscriber's
    /// side effects complete before the caller continues).
    /// </summary>
    public async Task SetCurrentChannelAsync(string channelId)
    {
        var (_, hasChanged) = await SetCurrentChannelCore(channelId);
        if (hasChanged)
        {
            var handler = ChannelChanged;
            if (handler is not null)
            {
                // Single intended subscriber (SiriusXMPlayer); enumerate defensively so a
                // mis-wired second handler is awaited sequentially rather than silently dropped.
                foreach (var d in handler.GetInvocationList().Cast<Func<string, Task>>())
                {
                    await d(channelId);
                }
            }
        }
    }

    /// <summary>
    /// Raised exactly once per genuine channel change. Single-subscriber (<see cref="SiriusXMPlayer"/>).
    /// </summary>
    public event Func<string, Task>? ChannelChanged;

    public void Dispose()
    {
        // Cleanup if needed
    }
}
