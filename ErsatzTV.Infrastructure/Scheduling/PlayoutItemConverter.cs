using System.Collections.Immutable;
using System.CommandLine.Parsing;
using System.Globalization;
using System.IO.Abstractions;
using ErsatzTV.Core;
using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Extensions;
using ErsatzTV.Core.FFmpeg;
using ErsatzTV.Core.Graphics;
using ErsatzTV.Core.Interfaces.Emby;
using ErsatzTV.Core.Interfaces.FFmpeg;
using ErsatzTV.Core.Interfaces.Jellyfin;
using ErsatzTV.Core.Interfaces.Plex;
using ErsatzTV.Core.Interfaces.Scheduling;
using ErsatzTV.Core.Security;
using ErsatzTV.FFmpeg.Format;
using ErsatzTV.FFmpeg.State;
using ErsatzTV.Infrastructure.Data;
using ErsatzTV.Infrastructure.Extensions;
using ErsatzTV.Infrastructure.Streaming.Graphics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MediaStream = ErsatzTV.Core.Domain.MediaStream;
using PlayoutItem = ErsatzTV.Core.Domain.PlayoutItem;

namespace ErsatzTV.Infrastructure.Scheduling;

public class PlayoutItemConverter(
    IFileSystem fileSystem,
    IPlexPathReplacementService plexPathReplacementService,
    IJellyfinPathReplacementService jellyfinPathReplacementService,
    IEmbyPathReplacementService embyPathReplacementService,
    ICustomStreamSelector customStreamSelector,
    IFFmpegStreamSelector ffmpegStreamSelector,
    IWatermarkSelector watermarkSelector,
    IGraphicsElementSelector graphicsElementSelector,
    IDbContextFactory<TvContext> dbContextFactory,
    ILogger<PlayoutItemConverter> logger) : IPlayoutItemConverter
{
    public static readonly string PlayoutVersion = "https://ersatztv.org/playout/version/0.0.8";

    public async Task<Option<Core.Next.PlayoutItem>> ToNext(
        string channelNumber,
        PlayoutItem playoutItem,
        CancellationToken cancellationToken)
    {
        await using TvContext dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        TimeSpan playoutOffset = TimeSpan.Zero;

        Option<Channel> maybeChannel = await dbContext.Channels
            .AsNoTracking()
            .Include(c => c.MirrorSourceChannel)
            .Filter(c => c.PlayoutSource == ChannelPlayoutSource.Mirror && c.MirrorSourceChannelId != null)
            .SelectOneAsync(
                c => c.Number == channelNumber,
                c => c.Number == channelNumber,
                cancellationToken);
        foreach (Channel channel in maybeChannel)
        {
            playoutOffset = channel.PlayoutOffset ?? TimeSpan.Zero;
        }

        Option<ChannelWatermark> maybeGlobalWatermark = await dbContext.ConfigElements
            .GetValue<int>(ConfigElementKey.FFmpegGlobalWatermarkId, cancellationToken)
            .BindT(watermarkId => dbContext.ChannelWatermarks
                .SelectOneAsync(w => w.Id, w => w.Id == watermarkId, cancellationToken));

        Option<Channel> maybeChannelForArtwork = await dbContext.Channels
            .AsNoTracking()
            .Include(c => c.Watermark)
            .Include(c => c.Artwork)
            .Include(c => c.FFmpegProfile)
            .ThenInclude(ff => ff.Resolution)
            .SingleOrDefaultAsync(c => c.Number == channelNumber, cancellationToken)
            .Map(Optional);

        return await ToNext(
            maybeChannelForArtwork,
            maybeGlobalWatermark,
            playoutOffset,
            playoutItem,
            Option<List<Subtitle>>.None,
            false,
            cancellationToken);
    }

    public async Task<Option<Core.Next.PlayoutItem>> ToNext(
        Option<Channel> maybeChannel,
        Option<ChannelWatermark> maybeGlobalWatermark,
        TimeSpan playoutOffset,
        PlayoutItem playoutItem,
        Option<List<Subtitle>> subtitles,
        bool shouldLogMessages,
        CancellationToken cancellationToken)
    {
        if (playoutItem is not DynamicPlayoutItem &&
            playoutItem.MediaItem is not Episode && playoutItem.MediaItem is not Movie &&
            playoutItem.MediaItem is not OtherVideo && playoutItem.MediaItem is not MusicVideo &&
            playoutItem.MediaItem is not RemoteStream && playoutItem.MediaItem is not Image &&
            playoutItem.MediaItem is not Song)
        {
            return Option<Core.Next.PlayoutItem>.None;
        }

        playoutItem.Start += playoutOffset;
        playoutItem.Finish += playoutOffset;

        // stable ids keep unchanged re-synced files identical
        var nextPlayoutItem = new Core.Next.PlayoutItem
        {
            Id = playoutItem switch
            {
                DynamicPlayoutItem => string.Create(
                    CultureInfo.InvariantCulture,
                    $"dynamic-{playoutItem.StartOffset.ToUnixTimeMilliseconds()}-{playoutItem.FinishOffset.ToUnixTimeMilliseconds()}"),

                // unsaved, e.g. fallback filler; next reuses subtitles and copy position for an equal id
                { Id: 0 } => string.Create(
                    CultureInfo.InvariantCulture,
                    $"unsaved-{playoutItem.StartOffset.ToUnixTimeMilliseconds()}-{playoutItem.MediaItemId}"),

                _ => playoutItem.Id.ToString(CultureInfo.InvariantCulture)
            },
            Start = playoutItem.StartOffset,
            Finish = playoutItem.FinishOffset
        };

        Option<Core.Next.Source> maybeSource = await SourceForItem(playoutItem, cancellationToken);
        if (maybeSource.IsNone)
        {
            return Option<Core.Next.PlayoutItem>.None;
        }

        foreach (Core.Next.Source source in maybeSource)
        {
            SetInOutPoints(playoutItem, source);
            nextPlayoutItem.Source = source;
        }

        if (playoutItem is not DynamicPlayoutItem)
        {
            MediaVersion headVersion = playoutItem.MediaItem.GetHeadVersion();
            var sourceVideoHints = headVersion.Streams
                .Where(s => s.MediaStreamKind is MediaStreamKind.Video)
                .Select(s => new Core.Next.VideoHint
                {
                    StreamIndex = s.Index,
                    Codec = CodecHint(s.Codec),
                    Height = headVersion.Height,
                    Width = headVersion.Width,
                    Profile = s.Profile,
                    FieldOrder = headVersion.VideoScanKind is VideoScanKind.Interlaced ? "tt" : "progressive",
                    PixFmt = string.IsNullOrWhiteSpace(s.PixelFormat)
                        ? PixelFormatForBitDepth(s.BitsPerRawSample)
                        : s.PixelFormat,
                    FrameRate = headVersion.RFrameRate,
                    SampleAspectRatio = headVersion.SampleAspectRatio,
                    DisplayAspectRatio = headVersion.DisplayAspectRatio,
                    ColorPrimaries = s.ColorPrimaries,
                    ColorRange = s.ColorRange,
                    ColorSpace = s.ColorSpace,
                    ColorTransfer = s.ColorTransfer,
                    DvProfile = s.DvProfile,
                    HasHdr10Metadata = s.HasHdr10Metadata,
                    Rotation = s.Rotation
                }).ToList();
            var sourceAudioHints = headVersion.Streams
                .Where(s => s.MediaStreamKind is MediaStreamKind.Audio)
                .Select(s => new Core.Next.AudioHint
                {
                    StreamIndex = s.Index,
                    Codec = CodecHint(s.Codec),
                    Channels = s.Channels
                }).ToList();
            var sourceSubtitleHints = headVersion.Streams
                .Where(s => s.MediaStreamKind is MediaStreamKind.Subtitle)
                .Select(s => new Core.Next.SubtitleHint
                {
                    StreamIndex = s.Index,
                    Codec = CodecHint(s.Codec)
                }).ToList();

            var durationForPlayout = playoutItem.MediaItem.GetDurationForPlayout();
            nextPlayoutItem.Source!.ProbeHint = new Core.Next.ProbeHint
            {
                Audio = sourceAudioHints,
                Video = sourceVideoHints,
                Subtitle = sourceSubtitleHints,
                DurationMs = (long)durationForPlayout.TotalMilliseconds,
                FormatName = FormatNameHint(playoutItem.MediaItem, headVersion)
            };

            // next plays silence for sources without audio
            bool hasAudio = headVersion.Streams.Any(s => s.MediaStreamKind is MediaStreamKind.Audio);
            bool hasVideo = headVersion.Streams.Any(s => s.MediaStreamKind is MediaStreamKind.Video && !s.AttachedPic);

            // items with no known streams keep their source as video
            if (hasAudio && !hasVideo)
            {
                foreach (Channel channel in maybeChannel)
                {
                    var audioSource = nextPlayoutItem.Source;

                    nextPlayoutItem.Source = null;
                    nextPlayoutItem.Tracks = new Core.Next.PlayoutItemTracks
                    {
                        Audio = new Core.Next.TrackSelection
                        {
                            Source = audioSource
                        },
                        Video = new Core.Next.TrackSelection
                        {
                            Source = playoutItem.MediaItem is Song
                                ? SongBackgroundSource(channel, playoutItem, durationForPlayout)
                                : BlackVideoSource(channel, durationForPlayout)
                        }
                    };
                }
            }

            foreach (Channel channel in maybeChannel)
            {
                var audioVersion = new MediaItemAudioVersion(playoutItem.MediaItem, headVersion);
                await SelectTracks(
                    channel,
                    playoutItem,
                    audioVersion,
                    nextPlayoutItem,
                    playoutItem.PreferredAudioLanguageCode ?? channel.PreferredAudioLanguageCode,
                    playoutItem.PreferredAudioTitle ?? channel.PreferredAudioTitle,
                    playoutItem.PreferredSubtitleLanguageCode ?? channel.PreferredSubtitleLanguageCode,
                    playoutItem.SubtitleMode ?? channel.SubtitleMode,
                    subtitles,
                    shouldLogMessages,
                    cancellationToken);
                SelectGraphics(
                    maybeGlobalWatermark,
                    channel,
                    playoutItem,
                    nextPlayoutItem,
                    headVersion.RFrameRate,
                    shouldLogMessages);
            }
        }

        return nextPlayoutItem;
    }

    // matches the legacy offline screen, which uses a custom background.png when present
    public Core.Next.PlayoutItem BackgroundImageToNext(DateTimeOffset start, DateTimeOffset finish)
    {
        string path = fileSystem.Path.Combine(FileSystemLayout.ResourcesCacheFolder, "background.png");
        if (!fileSystem.File.Exists(path))
        {
            path = fileSystem.Path.Combine(FileSystemLayout.ResourcesCacheFolder, "_background.png");
        }

        return new Core.Next.PlayoutItem
        {
            Id = Guid.NewGuid().ToString(),
            Start = start,
            Finish = finish,
            Source = new Core.Next.Source
            {
                SourceType = Core.Next.SourceType.Local,
                Path = path
            }
        };
    }

    private static Core.Next.Source SongBackgroundSource(
        Channel channel,
        PlayoutItem playoutItem,
        TimeSpan duration)
    {
        DateTimeOffset exp = UrlExpiry(playoutItem);
        string sig = InternalUrlSigner.Sign(exp, "song-background", $"{channel.Id}", $"{playoutItem.Id}");
        return new Core.Next.Source
        {
            SourceType = Core.Next.SourceType.Http,
            Uri =
                $"http://localhost:{Settings.StreamingPort}/internal/ffmpeg/song-background/{channel.Id}/{playoutItem.Id}?exp={exp.ToUnixTimeSeconds()}&sig={sig}",
            KeepAlive = false,
            Reconnect = true,
            ProbeHint = new Core.Next.ProbeHint
            {
                FormatName = "png_pipe",
                DurationMs = (long)duration.TotalMilliseconds,
                Video =
                [
                    new Core.Next.VideoHint
                    {
                        StreamIndex = 0,
                        Codec = "png",
                        Width = channel.FFmpegProfile.Resolution.Width,
                        Height = channel.FFmpegProfile.Resolution.Height,
                        PixFmt = new PixelFormatYuv420P().FFmpegName
                    }
                ]
            }
        };
    }

    private static Core.Next.Source BlackVideoSource(Channel channel, TimeSpan duration) =>
        new()
        {
            SourceType = Core.Next.SourceType.Lavfi,
            Params =
                $"color=c=black:s={channel.FFmpegProfile.Resolution.Width}x{channel.FFmpegProfile.Resolution.Height}",
            ProbeHint = new Core.Next.ProbeHint
            {
                DurationMs = (long)duration.TotalMilliseconds,
                Video =
                [
                    new Core.Next.VideoHint
                    {
                        StreamIndex = 0,
                        Codec = "rawvideo",
                        Width = channel.FFmpegProfile.Resolution.Width,
                        Height = channel.FFmpegProfile.Resolution.Height,
                        PixFmt = new PixelFormatYuv420P().FFmpegName
                    }
                ]
            }
        };

    // next requires a codec in each hint stream; "unknown" is what its own probe uses when ffprobe
    // can't name the codec
    private static string CodecHint(string codec) => string.IsNullOrWhiteSpace(codec) ? "unknown" : codec;

    // next defaults a missing format_name to mpegts, which hides still images and the container
    // from it; legacy doesn't store ffprobe's format_name, so the extension stands in for it
    private static string FormatNameHint(MediaItem mediaItem, MediaVersion headVersion)
    {
        if (mediaItem is Image)
        {
            string codec = headVersion.Streams
                .Find(s => s.MediaStreamKind is MediaStreamKind.Video)?.Codec;
            return codec switch
            {
                "png" => "png_pipe",
                "mjpeg" => "jpeg_pipe",
                "bmp" => "bmp_pipe",
                "tiff" => "tiff_pipe",
                "webp" => "webp_pipe",
                "gif" => "gif",
                _ => null
            };
        }

        string extension = Optional(headVersion.MediaFiles).Flatten().HeadOrNone()
            .Map(f => (Path.GetExtension(f.Path) ?? string.Empty).ToLowerInvariant())
            .IfNone(string.Empty);
        return extension switch
        {
            ".avi" => "avi",
            ".mkv" or ".mk3d" or ".webm" => "matroska,webm",
            ".mp4" or ".m4v" or ".mov" => "mov,mp4,m4a,3gp,3g2,mj2",
            ".wmv" or ".asf" => "asf",
            ".ts" or ".m2ts" or ".mts" => "mpegts",
            ".mpg" or ".mpeg" or ".vob" => "mpeg",
            _ => null
        };
    }

    private static string PixelFormatForBitDepth(int bitDepth)
    {
        return bitDepth switch
        {
            10 => "yuv420p10le",
            _ => "yuv420p"
        };
    }

    private async Task<Option<Core.Next.Source>> SourceForItem(
        PlayoutItem playoutItem,
        CancellationToken cancellationToken)
    {
        DateTimeOffset exp = UrlExpiry(playoutItem);

        if (playoutItem is DynamicPlayoutItem)
        {
            string sig = InternalUrlSigner.Sign(exp, "fallback");

            return new Core.Next.Source
            {
                SourceType = Core.Next.SourceType.Dynamic,
                Uri =
                    $"http://localhost:{Settings.StreamingPort}/internal/media/fallback?exp={exp.ToUnixTimeSeconds()}&sig={sig}",
                TimeoutUs = 20_000_000, // 20s
                RetryBudgetMs = 25_000, // 25s
                RetryBackoffMs = 250
            };
        }

        if (playoutItem.MediaItem is RemoteStream remoteStream)
        {
            if (!string.IsNullOrWhiteSpace(remoteStream.Url))
            {
                if (remoteStream.Url.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase))
                {
                    return new Core.Next.Source
                    {
                        SourceType = Core.Next.SourceType.Rtsp,
                        Uri = remoteStream.Url
                    };
                }

                return new Core.Next.Source
                {
                    SourceType = Core.Next.SourceType.Http,
                    Uri = remoteStream.Url,
                    IsLive = remoteStream.IsLive,
                    KeepAlive = true,
                    Reconnect = true
                };
            }

            if (!string.IsNullOrWhiteSpace(remoteStream.Script))
            {
                var split = CommandLineParser.SplitCommandLine(remoteStream.Script).ToList();
                if (split.Count > 0)
                {
                    var source = new Core.Next.Source
                    {
                        SourceType = Core.Next.SourceType.Script,
                        Command = split.Head(),
                        IsLive = remoteStream.IsLive
                    };

                    if (split.Count > 1)
                    {
                        source.Args = split.Tail().ToList();
                    }

                    return source;
                }
            }

            return Option<Core.Next.Source>.None;
        }

        string path = await playoutItem.MediaItem.GetLocalPath(
            plexPathReplacementService,
            jellyfinPathReplacementService,
            embyPathReplacementService,
            cancellationToken,
            log: false);

        // check filesystem first
        if (fileSystem.File.Exists(path))
        {
            return new Core.Next.Source
            {
                SourceType = Core.Next.SourceType.Local,
                Path = path,
            };
        }

        MediaFile file = playoutItem.MediaItem.GetHeadVersion().MediaFiles.Head();
        int mediaSourceId = playoutItem.MediaItem.LibraryPath.Library.MediaSourceId;
        if (file is PlexMediaFile pmf)
        {
            string sig = InternalUrlSigner.Sign(
                exp,
                "plex",
                $"{mediaSourceId}",
                $"{pmf.Key}");

            return new Core.Next.Source
            {
                SourceType = Core.Next.SourceType.Http,
                Uri =
                    $"http://localhost:{Settings.StreamingPort}/internal/media/plex/{mediaSourceId}/{pmf.Key}?exp={exp.ToUnixTimeSeconds()}&sig={sig}",
                KeepAlive = false,
                Reconnect = true
            };
        }

        Option<string> jellyfinItemId = playoutItem.MediaItem switch
        {
            JellyfinEpisode e => e.ItemId,
            JellyfinMovie m => m.ItemId,
            _ => None
        };

        foreach (string itemId in jellyfinItemId)
        {
            string sig = InternalUrlSigner.Sign(exp, "jellyfin", $"{itemId}");

            return new Core.Next.Source
            {
                SourceType = Core.Next.SourceType.Http,
                Uri =
                    $"http://localhost:{Settings.StreamingPort}/internal/media/jellyfin/{itemId}?exp={exp.ToUnixTimeSeconds()}&sig={sig}",
                KeepAlive = false,
                Reconnect = true
            };
        }

        // attempt to remotely stream emby
        Option<string> embyItemId = playoutItem.MediaItem switch
        {
            EmbyEpisode e => e.ItemId,
            EmbyMovie m => m.ItemId,
            _ => None
        };

        foreach (string itemId in embyItemId)
        {
            string sig = InternalUrlSigner.Sign(exp, "emby", $"{itemId}");

            return new Core.Next.Source
            {
                SourceType = Core.Next.SourceType.Http,
                Uri =
                    $"http://localhost:{Settings.StreamingPort}/internal/media/emby/{itemId}?exp={exp.ToUnixTimeSeconds()}&sig={sig}",
                KeepAlive = false,
                Reconnect = true
            };
        }

        return Option<Core.Next.Source>.None;
    }

    private async Task SelectTracks(
        Channel channel,
        PlayoutItem playoutItem,
        MediaItemAudioVersion audioVersion,
        Core.Next.PlayoutItem nextPlayoutItem,
        string preferredAudioLanguage,
        string preferredAudioTitle,
        string preferredSubtitleLanguage,
        ChannelSubtitleMode subtitleMode,
        Option<List<Subtitle>> subtitles,
        bool shouldLogMessages,
        CancellationToken cancellationToken)
    {
        List<Subtitle> allSubtitles = (await subtitles.IfNoneAsync(() => GetSubtitles(
            channel,
            audioVersion.MediaItem,
            playoutItem.Id,
            playoutItem.InPoint))).ToList();

        // TODO: external image subtitles
        allSubtitles.RemoveAll(s => s.IsImage && s.SubtitleKind is not SubtitleKind.Embedded);

        Option<MediaStream> maybeAudioStream = Option<MediaStream>.None;
        Option<Subtitle> maybeSubtitle = Option<Subtitle>.None;

        if (channel.StreamSelectorMode is ChannelStreamSelectorMode.Custom)
        {
            StreamSelectorResult result = await customStreamSelector.SelectStreams(
                channel,
                nextPlayoutItem.Start,
                audioVersion,
                allSubtitles,
                shouldLogMessages);
            maybeAudioStream = result.AudioStream;
            maybeSubtitle = result.Subtitle;
        }

        if (channel.StreamSelectorMode is ChannelStreamSelectorMode.Default || maybeAudioStream.IsNone)
        {
            maybeAudioStream =
                await ffmpegStreamSelector.SelectAudioStream(
                    audioVersion,
                    channel.StreamingMode,
                    channel,
                    preferredAudioLanguage,
                    preferredAudioTitle,
                    shouldLogMessages,
                    cancellationToken);

            maybeSubtitle =
                await ffmpegStreamSelector.SelectSubtitleStream(
                    allSubtitles.ToImmutableList(),
                    channel,
                    preferredSubtitleLanguage,
                    subtitleMode,
                    shouldLogMessages,
                    cancellationToken);
        }

        foreach (MediaStream audioStream in maybeAudioStream)
        {
            if (nextPlayoutItem.Tracks?.Audio?.StreamIndex is null)
            {
                nextPlayoutItem.Tracks ??= new Core.Next.PlayoutItemTracks();
                nextPlayoutItem.Tracks.Audio ??= new Core.Next.TrackSelection();
                nextPlayoutItem.Tracks.Audio.StreamIndex = audioStream.Index;
            }
        }

        foreach (Subtitle subtitle in maybeSubtitle)
        {
            if (subtitle.SubtitleKind is SubtitleKind.Embedded && subtitle.IsImage)
            {
                nextPlayoutItem.Tracks ??= new Core.Next.PlayoutItemTracks();
                nextPlayoutItem.Tracks.Subtitle = new Core.Next.TrackSelection
                {
                    StreamIndex = subtitle.StreamIndex,
                    // Without audio, the video source is on tracks.video rather than the item.
                    Source = nextPlayoutItem.Source is null ? nextPlayoutItem.Tracks.Video?.Source : null
                };
                continue;
            }

            foreach (Core.Next.Source source in SubtitleSource(playoutItem, subtitle, shouldLogMessages))
            {
                nextPlayoutItem.Tracks ??= new Core.Next.PlayoutItemTracks();
                nextPlayoutItem.Tracks.Subtitle = new Core.Next.TrackSelection { Source = source };
            }
        }
    }

    private Option<Core.Next.Source> SubtitleSource(
        PlayoutItem playoutItem,
        Subtitle subtitle,
        bool shouldLogMessages)
    {
        string path = subtitle.Path;
        bool isMediaServer = playoutItem.MediaItem is PlexMovie or PlexEpisode or PlexOtherVideo or
            JellyfinMovie or JellyfinEpisode or EmbyMovie or EmbyEpisode;
        bool isServerSidecar = isMediaServer && subtitle.SubtitleKind is SubtitleKind.Sidecar;

        if (subtitle.SubtitleKind is SubtitleKind.Embedded)
        {
            // burned text subtitles must have been extracted to a sidecar file
            if (!subtitle.IsExtracted || string.IsNullOrWhiteSpace(path))
            {
                return None;
            }

            path = Path.Combine(FileSystemLayout.SubtitleCacheFolder, path);
        }

        // jellyfin sidecars have no path; plex and emby store item ids
        bool isJellyfin = playoutItem.MediaItem is JellyfinMovie or JellyfinEpisode;
        bool isRemote = IsRemoteUri(path);
        bool isAvailable = isServerSidecar
            ? subtitle.Id > 0 && (isJellyfin || !string.IsNullOrWhiteSpace(path))
            : !string.IsNullOrWhiteSpace(path) && (isRemote || fileSystem.File.Exists(path));
        if (!isAvailable)
        {
            if (shouldLogMessages)
            {
                logger.LogWarning(
                    "Ignoring unavailable subtitle {SubtitleId} for media item {MediaItemId}",
                    subtitle.Id,
                    playoutItem.MediaItemId);
            }

            return None;
        }

        Core.Next.Source source;
        if (subtitle.SubtitleKind is SubtitleKind.Sidecar && subtitle.Id > 0)
        {
            DateTimeOffset exp = UrlExpiry(playoutItem);
            string sig = InternalUrlSigner.Sign(exp, "subtitle", $"{subtitle.Id}");
            source = new Core.Next.Source
            {
                SourceType = Core.Next.SourceType.Http,
                Uri =
                    $"http://localhost:{Settings.StreamingPort}/internal/media/subtitle/{subtitle.Id}?exp={exp.ToUnixTimeSeconds()}&sig={sig}",
                KeepAlive = false,
                Reconnect = true
            };
        }
        else if (isRemote)
        {
            source = new Core.Next.Source
            {
                SourceType = Core.Next.SourceType.Http,
                Uri = path,
                KeepAlive = false,
                Reconnect = true
            };
        }
        else
        {
            source = new Core.Next.Source
            {
                SourceType = Core.Next.SourceType.Local,
                Path = path
            };
        }

        // generated http credits already apply the item's in-point at the endpoint.
        // other subtitles retain media timestamps, and next applies the seek
        if (subtitle.SubtitleKind is not SubtitleKind.Generated || !isRemote)
        {
            SetInOutPoints(playoutItem, source);
        }

        source.ProbeHint = SubtitleProbeHint(subtitle);

        return source;
    }

    // match ffprobe on the served file (extraction writes mov_text as srt); unknown codecs are left for next to probe
    private static Core.Next.ProbeHint SubtitleProbeHint(Subtitle subtitle)
    {
        (string codec, string formatName) = subtitle.Codec?.ToLowerInvariant() switch
        {
            "subrip" or "srt" or "mov_text" => ("subrip", "srt"),
            "ass" or "ssa" => ("ass", "ass"),
            "webvtt" or "vtt" => ("webvtt", "webvtt"),
            _ => (null, null)
        };

        if (codec is null)
        {
            return null;
        }

        return new Core.Next.ProbeHint
        {
            Subtitle = [new Core.Next.SubtitleHint { StreamIndex = 0, Codec = codec }],
            FormatName = formatName
        };
    }

    private void SelectGraphics(
        Option<ChannelWatermark> maybeGlobalWatermark,
        Channel channel,
        PlayoutItem playoutItem,
        Core.Next.PlayoutItem nextPlayoutItem,
        string frameRate,
        bool shouldLogMessages)
    {
        nextPlayoutItem.Graphics ??= [];

        // match the legacy engine, which never overlays copied video; next would transcode every item
        if (channel.FFmpegProfile.VideoFormat is FFmpegProfileVideoFormat.Copy)
        {
            return;
        }

        List<WatermarkOptions> watermarks = watermarkSelector.SelectWatermarks(
            maybeGlobalWatermark,
            channel,
            playoutItem,
            playoutItem.StartOffset,
            shouldLogMessages: false);

        List<PlayoutItemGraphicsElement> graphicsElements = graphicsElementSelector.SelectGraphicsElements(
            channel,
            playoutItem,
            playoutItem.StartOffset,
            shouldLogMessages);

        if (watermarks.Count == 0 && graphicsElements.Count == 0)
        {
            return;
        }

        // the canvas costs a full-frame render and overlay for the whole item, so skip it
        // when every selected graphic is a plain watermark that next can overlay directly
        if (graphicsElements.Count == 0 && watermarks.All(IsMediaLayerWatermark))
        {
            nextPlayoutItem.Graphics.Clear();
            nextPlayoutItem.Graphics.AddRange(
                watermarks.OrderBy(wm => wm.Watermark.ZIndex).Select(ToMediaLayer));
            return;
        }

        var outputFrameSize = new Resolution
        {
            Width = channel.FFmpegProfile.Resolution.Width,
            Height = channel.FFmpegProfile.Resolution.Height,
        };

        // canvas cost scales with pixel count, and watermarks cover a small part of the frame
        Option<CanvasRegion> maybeRegion = graphicsElements.Count == 0
            ? CanvasRegionCalculator.ForWatermarks(watermarks, channel.FFmpegProfile, playoutItem.MediaItem.GetHeadVersion())
            : None;

        Core.Next.CanvasLayout canvasLayout = null;
        string regionValue = null;
        foreach (CanvasRegion region in maybeRegion)
        {
            outputFrameSize = new Resolution { Width = region.Width, Height = region.Height };
            canvasLayout = new Core.Next.CanvasLayout
            {
                Mode = Core.Next.Mode.Region,
                Origin = new Core.Next.CanvasPosition { X = region.X, Y = region.Y }
            };
            regionValue = region.ToString();
        }

        DateTimeOffset exp = UrlExpiry(playoutItem);

        string sig = InternalUrlSigner.Sign(
            exp,
            "graphics",
            channel.Number,
            $"{playoutItem.Id}",
            regionValue ?? string.Empty);
        string regionQuery = regionValue is null ? string.Empty : $"&region={regionValue}";

        var layer = new Core.Next.GraphicsLayer
        {
            Kind = Core.Next.GraphicsLayerKind.Canvas,
            Location = Core.Next.GraphicsLocation.TopLeft,
            Layout = canvasLayout,
            Source = new Core.Next.PlayoutItemSource
            {
                SourceType = Core.Next.SourceType.Http,
                Uri =
                    $"http://localhost:{Settings.StreamingPort}/internal/graphics/{channel.Number}/{playoutItem.Id}?exp={exp.ToUnixTimeSeconds()}&sig={sig}{regionQuery}",
                Reconnect = false,
                ProbeHint = new Core.Next.ProbeHint
                {
                    FormatName = "image2pipe",
                    Video =
                    [
                        new Core.Next.VideoHint
                        {
                            Codec = "qoi",
                            Width = outputFrameSize.Width,
                            Height = outputFrameSize.Height,
                            PixFmt = "rgba",
                            StreamIndex = 0,
                            FrameRate = frameRate,
                        }
                    ]
                }
            }
        };

        nextPlayoutItem.Graphics.Clear();
        nextPlayoutItem.Graphics.Add(layer);
    }

    private static bool IsMediaLayerWatermark(WatermarkOptions watermarkOptions) =>
        watermarkOptions.Watermark.Mode is ChannelWatermarkMode.Permanent or ChannelWatermarkMode.Intermittent;

    private static Core.Next.GraphicsLayer ToMediaLayer(WatermarkOptions watermarkOptions)
    {
        ChannelWatermark watermark = watermarkOptions.Watermark;

        var layer = new Core.Next.GraphicsLayer
        {
            Kind = Core.Next.GraphicsLayerKind.Media,
            Location = ToGraphics(watermark.Location),
            HorizontalMarginPercent = watermark.HorizontalMarginPercent,
            VerticalMarginPercent = watermark.VerticalMarginPercent,
            OpacityPercent = watermark.Opacity,
            StreamIndex = watermarkOptions.ImageStreamIndex.IfNone(0),
            WithinSourceContent = watermark.PlaceWithinSourceContent,
            WidthPercent = watermark.Size is WatermarkSize.Scaled ? watermark.WidthPercent : null,
            Source = IsRemoteUri(watermarkOptions.ImagePath)
                ? new Core.Next.PlayoutItemSource
                {
                    SourceType = Core.Next.SourceType.Http,
                    Uri = watermarkOptions.ImagePath
                }
                : new Core.Next.PlayoutItemSource
                {
                    SourceType = Core.Next.SourceType.Local,
                    Path = watermarkOptions.ImagePath
                }
        };

        if (watermark.Mode is ChannelWatermarkMode.Intermittent)
        {
            layer.Timing = new Core.Next.Timing
            {
                TimingType = Core.Next.TimingType.Periodic,
                Clock = Core.Next.PeriodicClock.Wall,
                FrequencyMs = watermark.FrequencyMinutes * 60 * 1000,
                HoldMs = watermark.DurationSeconds * 1000
            };
        }

        return layer;
    }

    private static Core.Next.GraphicsLocation ToGraphics(WatermarkLocation watermarkLocation) =>
        watermarkLocation switch
        {
            WatermarkLocation.TopMiddle => Core.Next.GraphicsLocation.TopCenter,
            WatermarkLocation.TopRight => Core.Next.GraphicsLocation.TopRight,
            WatermarkLocation.LeftMiddle => Core.Next.GraphicsLocation.CenterLeft,
            WatermarkLocation.MiddleCenter => Core.Next.GraphicsLocation.Center,
            WatermarkLocation.RightMiddle => Core.Next.GraphicsLocation.CenterRight,
            WatermarkLocation.BottomLeft => Core.Next.GraphicsLocation.BottomLeft,
            WatermarkLocation.BottomMiddle => Core.Next.GraphicsLocation.BottomCenter,
            WatermarkLocation.BottomRight => Core.Next.GraphicsLocation.BottomRight,
            _ => Core.Next.GraphicsLocation.TopLeft
        };

    private static async Task<List<Subtitle>> GetSubtitles(
        Channel channel,
        MediaItem mediaItem,
        int playoutItemId,
        TimeSpan playoutItemInPoint)
    {
        List<Subtitle> allSubtitles = mediaItem switch
        {
            Episode episode => await Optional(episode.EpisodeMetadata).Flatten().HeadOrNone()
                .Map(mm => mm.Subtitles ?? [])
                .IfNoneAsync([]),
            Movie movie => await Optional(movie.MovieMetadata).Flatten().HeadOrNone()
                .Map(mm => mm.Subtitles ?? [])
                .IfNoneAsync([]),
            MusicVideo musicVideo => channel.MusicVideoCreditsMode is ChannelMusicVideoCreditsMode.GenerateSubtitles
                ? GetMusicVideoSubtitles(channel, playoutItemId, playoutItemInPoint)
                : await Optional(musicVideo.MusicVideoMetadata).Flatten().HeadOrNone()
                    .Map(mm => mm.Subtitles ?? [])
                    .IfNoneAsync([]),
            OtherVideo otherVideo => await Optional(otherVideo.OtherVideoMetadata).Flatten().HeadOrNone()
                .Map(mm => mm.Subtitles ?? [])
                .IfNoneAsync([]),
            _ => []
        };

        bool isMediaServer = mediaItem is PlexMovie or PlexEpisode or PlexOtherVideo or
            JellyfinMovie or JellyfinEpisode or EmbyMovie or EmbyEpisode;

        if (isMediaServer)
        {
            // closed captions are currently unsupported
            allSubtitles = allSubtitles.Where(s => s.Codec != "eia_608").ToList();
        }

        return allSubtitles;
    }

    private static List<Subtitle> GetMusicVideoSubtitles(
        Channel channel,
        int playoutItemId,
        TimeSpan playoutItemInPoint)
    {
        if (channel.MusicVideoCreditsMode is not ChannelMusicVideoCreditsMode.GenerateSubtitles)
        {
            return [];
        }

        return [MusicVideoCreditsSubtitle.ForPlayoutItem(playoutItemId, playoutItemInPoint)];
    }

    // troubleshooting plays finished items, so their urls must stay valid.
    // the floor moves once per utc day so re-synced files stay identical
    private static DateTimeOffset UrlExpiry(PlayoutItem playoutItem)
    {
        var floor = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        return (playoutItem.FinishOffset > floor ? playoutItem.FinishOffset : floor) + TimeSpan.FromHours(2);
    }

    private static void SetInOutPoints(PlayoutItem playoutItem, Core.Next.Source source)
    {
        if (playoutItem is not DynamicPlayoutItem)
        {
            if (playoutItem.InPoint > TimeSpan.Zero)
            {
                source.InPointMs = (long)playoutItem.InPoint.TotalMilliseconds;
            }

            var duration = playoutItem.MediaItem.GetDurationForPlayout();
            if (playoutItem.OutPoint > TimeSpan.Zero && playoutItem.OutPoint < duration)
            {
                source.OutPointMs = (long)playoutItem.OutPoint.TotalMilliseconds;
            }
        }
    }

    private static bool IsRemoteUri(string path) =>
        Uri.TryCreate(path, UriKind.Absolute, out Uri uriResult)
        && (uriResult.Scheme == Uri.UriSchemeHttp ||
            uriResult.Scheme == Uri.UriSchemeHttps);
}
