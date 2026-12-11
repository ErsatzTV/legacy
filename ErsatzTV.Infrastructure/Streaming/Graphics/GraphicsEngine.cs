using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using ErsatzTV.Core;
using ErsatzTV.Core.Domain;
using ErsatzTV.Core.Interfaces.FFmpeg;
using ErsatzTV.Core.Interfaces.Metadata;
using ErsatzTV.Core.Interfaces.Repositories;
using ErsatzTV.Core.Interfaces.Streaming;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace ErsatzTV.Infrastructure.Streaming.Graphics;

public class GraphicsEngine(
    TemplateFunctions templateFunctions,
    GraphicsEngineFonts graphicsEngineFonts,
    ITempFilePool tempFilePool,
    IConfigElementRepository configElementRepository,
    ILocalStatisticsProvider localStatisticsProvider,
    ILogger<GraphicsEngine> logger)
    : IGraphicsEngine
{
    public async Task Run(GraphicsEngineContext context, PipeWriter pipeWriter, CancellationToken cancellationToken)
    {
        graphicsEngineFonts.LoadFonts(FileSystemLayout.FontsCacheFolder);

        Option<string> ffprobePath = await configElementRepository.GetValue<string>(
            ConfigElementKey.FFprobePath,
            cancellationToken);

        Option<string> ffmpegPath = await configElementRepository.GetValue<string>(
            ConfigElementKey.FFmpegPath,
            cancellationToken);

        var elements = new List<IGraphicsElement>();
        foreach (GraphicsElementContext element in context.Elements)
        {
            switch (element)
            {
                case WatermarkElementContext watermarkElementContext:
                    var watermark = new WatermarkElement(watermarkElementContext.Options, logger);
                    if (watermark.IsValid)
                    {
                        elements.Add(watermark);
                    }

                    break;

                case ImageElementDataContext imageElementContext:
                    elements.Add(new ImageElement(imageElementContext.ImageElement, logger));
                    break;

                case TextElementDataContext textElementContext:
                    elements.Add(new TextElement(graphicsEngineFonts, textElementContext.TextElement, logger));
                    break;

                case MotionElementDataContext motionElementDataContext:
                    elements.Add(
                        new MotionElement(
                            motionElementDataContext.MotionElement,
                            ffprobePath,
                            ffmpegPath,
                            localStatisticsProvider,
                            logger));
                    break;

                case ScriptElementDataContext scriptElementDataContext:
                    elements.Add(new ScriptElement(scriptElementDataContext.ScriptElement, logger));
                    break;

                case SubtitleElementDataContext subtitleElementContext:
                {
                    var variables = context.TemplateVariables.ToDictionary();
                    foreach (KeyValuePair<string, string> variable in subtitleElementContext.Variables)
                    {
                        variables.Add(variable.Key, variable.Value);
                    }

                    var subtitleElement = new SubtitleElement(
                        templateFunctions,
                        tempFilePool,
                        subtitleElementContext.SubtitleElement,
                        ffmpegPath,
                        variables,
                        logger);

                    elements.Add(subtitleElement);
                    break;
                }
            }
        }

        long initStart = Stopwatch.GetTimestamp();

        // initialize all elements
        await Task.WhenAll(elements.Select(e => e.InitializeAsync(context, cancellationToken)));

        double initMs = Stopwatch.GetElapsedTime(initStart).TotalMilliseconds;

        long frameCount = 0;
        var totalFrames = (long)(context.Duration.TotalSeconds * context.FrameRate.ParsedFrameRate);

        // elements use full-frame coordinates
        (int originX, int originY, int width, int height) = context.Region.Match(
            r => (r.X, r.Y, r.Width, r.Height),
            () => (0, 0, context.FrameSize.Width, context.FrameSize.Height));
        int frameBufferSize = width * height * 4; // BGRA = 4 bytes
        var skImageInfo = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);

        using var paint = new SKPaint();
        var preparedElementImages = new List<PreparedElementImage>(elements.Count);

        var prepareTasks = new List<Task<Option<PreparedElementImage>>>(elements.Count);

        foreach (IGraphicsElement element in elements.OrderBy(e => e.ZIndex))
        {
            logger.LogDebug(
                "Graphics element {Element} will draw with ZIndex {ZIndex}",
                element.DebugKey,
                element.ZIndex);
        }

        long emptyFrames = 0;
        long reusedFrames = 0;
        long loopStart = Stopwatch.GetTimestamp();

        byte[] frameBuffer = null;
        SKSurface persistentSurface = null;
        var persistentSurfaceFailed = false;
        var lastFrameKeys = new List<FrameLayerKey>(elements.Count);
        var hasLastFrame = false;
        byte cachedFilterAlpha = 0;
        SKColorFilter cachedColorFilter = null;

        try
        {
            // `content_total_seconds` - the total number of seconds in the content
            TimeSpan contentTotalTime = context.Seek + context.ContentTotalDuration;

            while (!cancellationToken.IsCancellationRequested && frameCount < totalFrames)
            {
                // seconds since this specific stream started
                double streamTimeSeconds = frameCount / context.FrameRate.ParsedFrameRate;
                var streamTime = TimeSpan.FromSeconds(streamTimeSeconds);

                // `content_seconds` - the total number of seconds the frame is into the content
                TimeSpan contentTime = context.Seek + streamTime;

                // `time_of_day_seconds` - the total number of seconds the frame is since midnight
                DateTimeOffset frameTime = context.ContentStartTime + contentTime;

                // `channel_seconds` - the total number of seconds the frame is from when the channel started/activated
                TimeSpan channelTime = frameTime - context.ChannelStartTime;

                // prepare images outside mutate to allow async image generation
                prepareTasks.Clear();
                foreach (var element in elements)
                {
                    if (!element.IsFinished)
                    {
                        Task<Option<PreparedElementImage>> task = SafePrepareImage(
                            element,
                            frameTime.TimeOfDay,
                            contentTime,
                            contentTotalTime,
                            channelTime,
                            cancellationToken);

                        prepareTasks.Add(task);
                    }
                }

                Option<PreparedElementImage>[] results = await Task.WhenAll(prepareTasks);

                preparedElementImages.Clear();
                foreach (Option<PreparedElementImage> result in results)
                {
                    foreach (var preparedImage in result)
                    {
                        preparedElementImages.Add(preparedImage);
                    }
                }

                Memory<byte> memory = pipeWriter.GetMemory(frameBufferSize);

                if (preparedElementImages.Count == 0)
                {
                    emptyFrames++;
                    memory.Span.Slice(0, frameBufferSize).Clear();
                }
                else
                {
                    preparedElementImages.Sort((a, b) => a.ZIndex.CompareTo(b.ZIndex));

                    if (hasLastFrame && MatchesLastFrame(preparedElementImages, lastFrameKeys))
                    {
                        reusedFrames++;
                        frameBuffer.AsSpan().CopyTo(memory.Span);
                    }
                    else if (!persistentSurfaceFailed && AllCacheable(preparedElementImages))
                    {
                        if (persistentSurface is null)
                        {
                            frameBuffer ??= GC.AllocateUninitializedArray<byte>(frameBufferSize, pinned: true);
                            persistentSurface = SKSurface.Create(
                                skImageInfo,
                                Marshal.UnsafeAddrOfPinnedArrayElement(frameBuffer, 0),
                                width * 4);

                            if (persistentSurface is null)
                            {
                                persistentSurfaceFailed = true;
                                frameBuffer = null;
                                logger.LogWarning("Failed to create SKSurface for frame");
                            }
                        }

                        if (persistentSurface is not null)
                        {
                            DrawFrame(
                                persistentSurface.Canvas,
                                originX,
                                originY,
                                preparedElementImages,
                                paint,
                                ref cachedFilterAlpha,
                                ref cachedColorFilter);
                            frameBuffer.AsSpan().CopyTo(memory.Span);
                            RecordLastFrame(preparedElementImages, lastFrameKeys);
                            hasLastFrame = true;
                        }
                        else
                        {
                            memory.Span.Slice(0, frameBufferSize).Clear();
                        }
                    }
                    else
                    {
                        unsafe
                        {
                            using System.Buffers.MemoryHandle handle = memory.Pin();
                            using var surface = SKSurface.Create(skImageInfo, (IntPtr)handle.Pointer, width * 4);
                            if (surface is null)
                            {
                                logger.LogWarning("Failed to create SKSurface for frame");
                                memory.Span.Slice(0, frameBufferSize).Clear();
                            }
                            else
                            {
                                DrawFrame(
                                    surface.Canvas,
                                    originX,
                                    originY,
                                    preparedElementImages,
                                    paint,
                                    ref cachedFilterAlpha,
                                    ref cachedColorFilter);
                            }
                        }
                    }
                }

                pipeWriter.Advance(frameBufferSize);
                await pipeWriter.FlushAsync(cancellationToken);

                frameCount++;
            }
        }
        catch (Exception)
        {
            // do nothing; don't want to throw on a background task
        }
        finally
        {
            double loopMs = Stopwatch.GetElapsedTime(loopStart).TotalMilliseconds;
            double fps = loopMs > 0 ? frameCount / (loopMs / 1000.0) : 0;

            cachedColorFilter?.Dispose();
            persistentSurface?.Dispose();
            frameBuffer = null;

            await pipeWriter.CompleteAsync();

            foreach (IDisposable element in elements.OfType<IDisposable>())
            {
                element.Dispose();
            }

            logger.LogDebug(
                "Graphics engine finished: ch={Channel} seek={Seek} size={Width}x{Height} frames={Frames}/{Total} empty={Empty} reused={Reused} init={InitMs:F1}ms loop={LoopMs:F1}ms ({Fps:F1} fps)",
                context.ChannelNumber,
                context.Seek,
                width,
                height,
                frameCount,
                totalFrames,
                emptyFrames,
                reusedFrames,
                initMs,
                loopMs,
                fps);
        }
    }

    private static void DrawFrame(
        SKCanvas canvas,
        int originX,
        int originY,
        List<PreparedElementImage> preparedElementImages,
        SKPaint paint,
        ref byte cachedFilterAlpha,
        ref SKColorFilter cachedColorFilter)
    {
        canvas.Clear(SKColors.Transparent);
        canvas.Save();
        canvas.Translate(-originX, -originY);

        foreach (PreparedElementImage preparedImage in preparedElementImages)
        {
            // Optimization: Skip BlendMode if opacity is full
            if (preparedImage.Opacity < 0.99f)
            {
                var alpha = (byte)(preparedImage.Opacity * 255);
                if (cachedColorFilter is null || cachedFilterAlpha != alpha)
                {
                    cachedColorFilter?.Dispose();
                    cachedColorFilter = SKColorFilter.CreateBlendMode(
                        SKColors.White.WithAlpha(alpha),
                        SKBlendMode.Modulate);
                    cachedFilterAlpha = alpha;
                }

                paint.ColorFilter = cachedColorFilter;
                canvas.DrawBitmap(
                    preparedImage.Image,
                    preparedImage.Point,
                    SKSamplingOptions.Default,
                    paint);
            }
            else
            {
                paint.ColorFilter = null;
                canvas.DrawBitmap(
                    preparedImage.Image,
                    preparedImage.Point,
                    SKSamplingOptions.Default,
                    paint);
            }

            if (preparedImage.Dispose)
            {
                preparedImage.Image.Dispose();
            }
        }

        canvas.Restore();
        canvas.Flush();
    }

    private static bool AllCacheable(List<PreparedElementImage> current)
    {
        foreach (PreparedElementImage img in current)
        {
            if (!img.IsImmutable || img.Dispose)
            {
                return false;
            }
        }

        return true;
    }

    private static bool MatchesLastFrame(
        List<PreparedElementImage> current,
        List<FrameLayerKey> lastFrameKeys)
    {
        if (current.Count != lastFrameKeys.Count)
        {
            return false;
        }

        for (var i = 0; i < current.Count; i++)
        {
            PreparedElementImage img = current[i];
            if (!img.IsImmutable || img.Dispose)
            {
                return false;
            }

            byte alpha = img.Opacity < 0.99f ? (byte)(img.Opacity * 255) : (byte)255;
            FrameLayerKey prev = lastFrameKeys[i];
            if (!ReferenceEquals(img.Image, prev.Image) ||
                img.Point != prev.Point ||
                alpha != prev.Alpha ||
                img.ZIndex != prev.ZIndex)
            {
                return false;
            }
        }

        return true;
    }

    private static void RecordLastFrame(
        List<PreparedElementImage> current,
        List<FrameLayerKey> lastFrameKeys)
    {
        lastFrameKeys.Clear();
        foreach (PreparedElementImage img in current)
        {
            byte alpha = img.Opacity < 0.99f ? (byte)(img.Opacity * 255) : (byte)255;
            lastFrameKeys.Add(new FrameLayerKey(img.Image, img.Point, alpha, img.ZIndex));
        }
    }

    private readonly record struct FrameLayerKey(SKBitmap Image, SKPointI Point, byte Alpha, int ZIndex);

    private async Task<Option<PreparedElementImage>> SafePrepareImage(
        IGraphicsElement element,
        TimeSpan frameTimeOfDay,
        TimeSpan contentTime,
        TimeSpan contentTotalTime,
        TimeSpan channelTime,
        CancellationToken ct)
    {
        try
        {
            return await element.PrepareImage(
                frameTimeOfDay,
                contentTime,
                contentTotalTime,
                channelTime,
                ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to render element {Type}. Disabling.", element.GetType().Name);

            element.IsFinished = true;

            return Option<PreparedElementImage>.None;
        }
    }
}
