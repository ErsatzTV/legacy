using System.Diagnostics;
using System.IO.Pipelines;
using ErsatzTV.Core;
using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Extensions;
using ErsatzTV.Core.FFmpeg;
using ErsatzTV.Core.Interfaces.FFmpeg;
using ErsatzTV.Core.Interfaces.Streaming;
using ErsatzTV.Core.Interfaces.Troubleshooting;
using ErsatzTV.FFmpeg;
using ErsatzTV.Infrastructure.Data;
using ErsatzTV.Infrastructure.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ErsatzTV.Application.Streaming;

public class GetGraphicsCanvasStreamHandler(
    IDbContextFactory<TvContext> dbContextFactory,
    IWatermarkSelector watermarkSelector,
    IGraphicsElementSelector graphicsElementSelector,
    IGraphicsEngineContextFactory graphicsEngineContextFactory,
    IGraphicsEngine graphicsEngine,
    IFFmpegSegmenterService ffmpegSegmenterService,
    ITroubleshootingPlayoutItemStore troubleshootingPlayoutItemStore,
    ILogger<GetGraphicsCanvasStreamHandler> logger)
    : IRequestHandler<GetGraphicsCanvasStream, Option<Stream>>
{
    public async Task<Option<Stream>> Handle(GetGraphicsCanvasStream request, CancellationToken cancellationToken)
    {
        long setupStart = Stopwatch.GetTimestamp();
        await using TvContext dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);

        Option<CanvasItem> maybeCanvasItem = request.ChannelNumber == FileSystemLayout.TranscodeTroubleshootingChannel
            ? troubleshootingPlayoutItemStore.Current().Map(t => new CanvasItem(t.Channel, t.PlayoutItem, None))
            : await LoadCanvasItem(dbContext, request, cancellationToken);

        foreach ((Channel channel, PlayoutItem playoutItem, Option<ChannelWatermark> maybeGlobalWatermark) in maybeCanvasItem)
        {
            DateTimeOffset contentStart = playoutItem.StartOffset;
            DateTimeOffset now = contentStart + request.Offset;
            DateTimeOffset finish = playoutItem.FinishOffset < now + request.Duration
                ? playoutItem.FinishOffset
                : now + request.Duration;

            // a stale offset past the item's finish still gets the requested duration so
            // next's ffmpeg never sees an empty stream
            if (finish <= now)
            {
                logger.LogWarning(
                    "Graphics canvas request for playout item {PlayoutItemId} at offset {Offset} is past item finish {Finish}",
                    playoutItem.Id,
                    request.Offset,
                    playoutItem.FinishOffset);

                finish = now + request.Duration;
            }

            List<WatermarkOptions> watermarks = watermarkSelector.SelectWatermarks(
                maybeGlobalWatermark,
                channel,
                playoutItem,
                now,
                shouldLogMessages: false);

            List<PlayoutItemGraphicsElement> graphicsElements = graphicsElementSelector.SelectGraphicsElements(
                channel,
                playoutItem,
                now,
                shouldLogMessages: false);

            DateTimeOffset channelStartTime = contentStart;
            if (ffmpegSegmenterService.TryGetWorker(request.ChannelNumber, out IHlsSessionWorker worker))
            {
                channelStartTime = worker.GetModel().StartedAt;
            }

            MediaVersion headVersion = playoutItem.MediaItem.GetHeadVersion();
            // the engine derives content_total_seconds as Seek + ContentTotalDuration, so this is
            // the time remaining in the item (legacy passes finish - now), not the media duration
            TimeSpan contentTotalDuration = playoutItem.FinishOffset > now
                ? playoutItem.FinishOffset - now
                : finish - now;

            Option<GraphicsEngineContext> maybeContext = await graphicsEngineContextFactory.Create(
                channel,
                playoutItem.MediaItem,
                headVersion,
                watermarks,
                graphicsElements,
                request.FrameRate,
                channelStartTime,
                contentStart,
                playoutItem.FinishOffset,
                request.Offset,
                finish - now,
                contentTotalDuration,
                cancellationToken);

            // nothing selected (channel edited since sync): stream transparent frames rather
            // than an error, which would kill next's ffmpeg for the whole chunk
            GraphicsEngineContext context = maybeContext.IfNone(
                () => new GraphicsEngineContext(
                    channel.Number,
                    playoutItem.MediaItem,
                    Elements: [],
                    TemplateVariables: [],
                    channel.FFmpegProfile.Resolution,
                    channel.FFmpegProfile.Resolution,
                    request.FrameRate,
                    channelStartTime,
                    contentStart,
                    playoutItem.FinishOffset,
                    request.Offset,
                    finish - now,
                    contentTotalDuration)) with
            {
                // next places the canvas from the playout, so use the signed region even if the channel changed
                Region = request.Region
            };

            double setupMs = Stopwatch.GetElapsedTime(setupStart).TotalMilliseconds;
            Resolution canvasResolution = context.Region.Match(
                r => new Resolution { Width = r.Width, Height = r.Height },
                () => channel.FFmpegProfile.Resolution);

            logger.LogDebug(
                "Graphics perf [canvas-start]: ch={ChannelNumber} item={PlayoutItemId} offset={Offset} dur={Duration} rate={FrameRate} size={Width}x{Height} region={Region} elements={ElementCount} setup={SetupMs:F1}ms",
                channel.Number,
                playoutItem.Id,
                request.Offset,
                finish - now,
                request.FrameRate.RFrameRate,
                canvasResolution.Width,
                canvasResolution.Height,
                context.Region.Match(r => r.ToString(), () => "full"),
                context.Elements.Count,
                setupMs);

            return StartCanvas(
                canvasResolution,
                context,
                cancellationToken);
        }

        logger.LogWarning(
            "Unable to locate playout item {PlayoutItemId} for graphics canvas on channel {ChannelNumber}",
            request.PlayoutItemId,
            request.ChannelNumber);

        return None;
    }

    private sealed record CanvasItem(Channel Channel, PlayoutItem PlayoutItem, Option<ChannelWatermark> GlobalWatermark);

    private static async Task<Option<CanvasItem>> LoadCanvasItem(
        TvContext dbContext,
        GetGraphicsCanvasStream request,
        CancellationToken cancellationToken)
    {
        Option<Channel> maybeChannel = await dbContext.Channels
            .AsNoTracking()
            .Include(c => c.FFmpegProfile)
            .ThenInclude(p => p.Resolution)
            .Include(c => c.Watermark)
            .Include(c => c.Artwork)
            .Include(c => c.MirrorSourceChannel)
            .SelectOneAsync(c => c.Number, c => c.Number == request.ChannelNumber, cancellationToken);

        foreach (Channel channel in maybeChannel)
        {
            // mirror channels play the source channel's items shifted by the playout offset,
            // matching what SyncNextPlayoutHandler wrote for next
            TimeSpan playoutOffset = TimeSpan.Zero;
            string sourceChannelNumber = channel.Number;
            if (channel.PlayoutSource is ChannelPlayoutSource.Mirror && channel.MirrorSourceChannel is not null)
            {
                sourceChannelNumber = channel.MirrorSourceChannel.Number;
                playoutOffset = channel.PlayoutOffset ?? TimeSpan.Zero;
            }

            Option<PlayoutItem> maybePlayoutItem = await dbContext.PlayoutItems
                .AsNoTracking()
                .Where(i => i.Id == request.PlayoutItemId && i.Playout.Channel.Number == sourceChannelNumber)
                .IncludeForNextPlayout()
                .AsSplitQuery()
                .SingleOrDefaultAsync(cancellationToken)
                .Map(Optional);

            foreach (PlayoutItem playoutItem in maybePlayoutItem)
            {
                playoutItem.Start += playoutOffset;
                playoutItem.Finish += playoutOffset;

                Option<ChannelWatermark> maybeGlobalWatermark = await dbContext.ConfigElements
                    .GetValue<int>(ConfigElementKey.FFmpegGlobalWatermarkId, cancellationToken)
                    .BindT(watermarkId => dbContext.ChannelWatermarks
                        .SelectOneAsync(w => w.Id, w => w.Id == watermarkId, cancellationToken));

                return new CanvasItem(channel, playoutItem, maybeGlobalWatermark);
            }
        }

        return None;
    }

    private Stream StartCanvas(
        Resolution resolution,
        GraphicsEngineContext context,
        CancellationToken cancellationToken)
    {
        var outputPipe = new Pipe();

        long canvasStart = Stopwatch.GetTimestamp();
        Task engineTask = graphicsEngine.Run(
            context,
            outputPipe.Writer,
            cancellationToken,
            GraphicsOutputFormat.QoiRgba);

        _ = engineTask.ContinueWith(
            (t, _) =>
            {
                double wallMs = Stopwatch.GetElapsedTime(canvasStart).TotalMilliseconds;
                logger.LogDebug(
                    "Graphics perf [canvas-end]: ch={ChannelNumber} offset={Offset} size={Width}x{Height} wall={WallMs:F1}ms status={Status}",
                    context.ChannelNumber,
                    context.Seek,
                    resolution.Width,
                    resolution.Height,
                    wallMs,
                    t.Status);

                outputPipe.Writer.Complete(t.Exception);
            },
            null,
            TaskScheduler.Default);

        return outputPipe.Reader.AsStream();
    }
}
