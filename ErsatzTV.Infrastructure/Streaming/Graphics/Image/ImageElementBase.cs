using ErsatzTV.Core.Domain;
using ErsatzTV.FFmpeg.State;
using Microsoft.Extensions.Caching.Memory;
using SkiaSharp;

namespace ErsatzTV.Infrastructure.Streaming.Graphics;

public abstract class ImageElementBase : GraphicsElement, IDisposable
{
    private const long MaxCacheBytes = 32 * 1024 * 1024;
    private const long MaxCacheEntryBytes = 16 * 1024 * 1024;

    private static readonly MemoryCache FrameCache = new(new MemoryCacheOptions { SizeLimit = MaxCacheBytes });

    private CachedImageFrames _cachedFrames;

    protected SKPointI Location { get; private set; }

    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
        Interlocked.Exchange(ref _cachedFrames, null)?.Release();
    }

    protected async Task LoadImage(
        Resolution squarePixelFrameSize,
        Resolution frameSize,
        string image,
        WatermarkLocation location,
        bool scale,
        double? scaleWidthPercent,
        double? horizontalMarginPercent,
        double? verticalMarginPercent,
        bool placeWithinSourceContent,
        CancellationToken cancellationToken)
    {
        bool isRemoteUri = Uri.TryCreate(image, UriKind.Absolute, out Uri uriResult)
                           && (uriResult.Scheme == Uri.UriSchemeHttp || uriResult.Scheme == Uri.UriSchemeHttps);

        ImageCacheKey? cacheKey = null;
        if (!isRemoteUri && !string.IsNullOrWhiteSpace(image))
        {
            var fileInfo = new FileInfo(image);
            if (fileInfo.Exists)
            {
                cacheKey = new ImageCacheKey(
                    image,
                    fileInfo.LastWriteTimeUtc.Ticks,
                    fileInfo.Length,
                    frameSize.Width,
                    scale,
                    scaleWidthPercent);

                if (FrameCache.TryGetValue(cacheKey.Value, out CachedImageFrames existing) && existing.TryAddRef())
                {
                    AssignFrames(
                        existing,
                        squarePixelFrameSize,
                        frameSize,
                        location,
                        scale,
                        scaleWidthPercent,
                        horizontalMarginPercent,
                        verticalMarginPercent,
                        placeWithinSourceContent);
                    return;
                }
            }
        }

        byte[] imageBytes;
        if (isRemoteUri)
        {
            using var client = new HttpClient();
            imageBytes = await client.GetByteArrayAsync(uriResult, cancellationToken);
        }
        else
        {
            imageBytes = await File.ReadAllBytesAsync(image!, cancellationToken);
        }

        using SKData data = SKData.CreateCopy(imageBytes);
        using SKCodec codec = SKCodec.Create(data)
                              ?? throw new InvalidOperationException($"Unsupported image format: {image}");

        int sourceWidth = codec.Info.Width;
        int sourceHeight = codec.Info.Height;

        SKRectI bounds = CalculateBounds(
            squarePixelFrameSize,
            frameSize,
            sourceWidth,
            sourceHeight,
            location,
            scale,
            scaleWidthPercent,
            horizontalMarginPercent,
            verticalMarginPercent,
            placeWithinSourceContent);

        int scaledWidth = bounds.Width;
        int scaledHeight = bounds.Height;

        var info = new SKImageInfo(sourceWidth, sourceHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        SKCodecFrameInfo[] frameInfo = codec.FrameInfo;

        ushort repeatCount = 0;
        // read after FrameInfo; gif reports infinite before that
        // skia 0 means play once, but 0 means forever here
        if (codec.EncodedFormat == SKEncodedImageFormat.Gif)
        {
            repeatCount = codec.RepetitionCount < 0 ? (ushort)0 : (ushort)Math.Max(codec.RepetitionCount, 1);
        }

        List<ApngFrame> decodedFrames;

        if (frameInfo.Length == 0 && codec.EncodedFormat == SKEncodedImageFormat.Png)
        {
            decodedFrames = ApngDecoder.Decode(imageBytes, info);
            if (decodedFrames.Count == 0)
            {
                decodedFrames = [new ApngFrame(DecodeFrame(codec, info, 0, -1, []), 1.0 / 60.0)];
            }
        }
        else if (frameInfo.Length == 0)
        {
            decodedFrames = [new ApngFrame(DecodeFrame(codec, info, 0, -1, []), 1.0 / 60.0)];
        }
        else
        {
            decodedFrames = DecodeAnimatedCodec(codec, info, frameInfo);
        }

        CachedImageFrames built = BuildScaledAndTrimmedFrames(
            decodedFrames,
            info,
            sourceWidth,
            sourceHeight,
            scaledWidth,
            scaledHeight,
            repeatCount);

        AssignFrames(
            built,
            squarePixelFrameSize,
            frameSize,
            location,
            scale,
            scaleWidthPercent,
            horizontalMarginPercent,
            verticalMarginPercent,
            placeWithinSourceContent);

        if (cacheKey.HasValue && built.TotalBytes <= MaxCacheEntryBytes && built.TryAddRef())
        {
            var options = new MemoryCacheEntryOptions
            {
                Size = Math.Max(1, built.TotalBytes),
                SlidingExpiration = TimeSpan.FromMinutes(10)
            };
            options.RegisterPostEvictionCallback((_, value, _, _) => (value as CachedImageFrames)?.Release());
            FrameCache.Set(cacheKey.Value, built, options);
        }
    }

    private void AssignFrames(
        CachedImageFrames frames,
        Resolution squarePixelFrameSize,
        Resolution frameSize,
        WatermarkLocation location,
        bool scale,
        double? scaleWidthPercent,
        double? horizontalMarginPercent,
        double? verticalMarginPercent,
        bool placeWithinSourceContent)
    {
        Interlocked.Exchange(ref _cachedFrames, frames)?.Release();

        SKRectI bounds = CalculateBounds(
            squarePixelFrameSize,
            frameSize,
            frames.SourceWidth,
            frames.SourceHeight,
            location,
            scale,
            scaleWidthPercent,
            horizontalMarginPercent,
            verticalMarginPercent,
            placeWithinSourceContent);

        Location = new SKPointI(bounds.Left + frames.TrimOffset.X, bounds.Top + frames.TrimOffset.Y);
    }

    private static List<ApngFrame> DecodeAnimatedCodec(SKCodec codec, SKImageInfo info, SKCodecFrameInfo[] frameInfo)
    {
        var rawFrames = new SKBitmap[frameInfo.Length];
        var result = new List<ApngFrame>(frameInfo.Length);
        try
        {
            for (var i = 0; i < frameInfo.Length; i++)
            {
                rawFrames[i] = DecodeFrame(codec, info, i, frameInfo[i].RequiredFrame, rawFrames);
                double frameDelay = frameInfo[i].Duration / 1000.0;
                result.Add(new ApngFrame(rawFrames[i], frameDelay));
            }

            return result;
        }
        catch
        {
            foreach (SKBitmap frame in rawFrames)
            {
                frame?.Dispose();
            }

            throw;
        }
    }

    private static CachedImageFrames BuildScaledAndTrimmedFrames(
        List<ApngFrame> sourceFrames,
        SKImageInfo info,
        int sourceWidth,
        int sourceHeight,
        int scaledWidth,
        int scaledHeight,
        ushort repeatCount)
    {
        var scaledBitmaps = new List<SKBitmap>(sourceFrames.Count);
        var finalFrames = new List<SKBitmap>(sourceFrames.Count);
        var ownedByFinal = new System.Collections.Generic.HashSet<SKBitmap>();
        var frameDelays = new List<double>(sourceFrames.Count);
        double animatedDurationSeconds = 0;

        try
        {
            SKImageInfo scaledInfo = info.WithSize(scaledWidth, scaledHeight);
            SKRectI union = SKRectI.Empty;

            foreach (ApngFrame frame in sourceFrames)
            {
                SKBitmap scaled = Scale(frame.Bitmap, scaledInfo);
                scaledBitmaps.Add(scaled);

                SKRectI visible = GetVisibleBounds(scaled);
                if (!visible.IsEmpty)
                {
                    union = union.IsEmpty ? visible : SKRectI.Union(union, visible);
                }
            }

            SKPointI trimOffset;
            if (union.IsEmpty)
            {
                var emptyBitmap = new SKBitmap(info.WithSize(1, 1));
                emptyBitmap.Erase(SKColors.Transparent);
                emptyBitmap.SetImmutable();
                finalFrames.Add(emptyBitmap);
                ownedByFinal.Add(emptyBitmap);
                double totalDelay = sourceFrames.Sum(f => f.DelaySeconds);
                frameDelays.Add(totalDelay > 0 ? totalDelay : 1.0 / 60.0);
                animatedDurationSeconds = frameDelays[0];
                trimOffset = SKPointI.Empty;
            }
            else
            {
                bool needsCrop = union.Left > 0 || union.Top > 0 ||
                                 union.Width < scaledWidth || union.Height < scaledHeight;
                trimOffset = new SKPointI(union.Left, union.Top);

                for (var i = 0; i < scaledBitmaps.Count; i++)
                {
                    SKBitmap finalBitmap = needsCrop
                        ? Crop(scaledBitmaps[i], union, info)
                        : scaledBitmaps[i];
                    finalBitmap.SetImmutable();
                    finalFrames.Add(finalBitmap);
                    ownedByFinal.Add(finalBitmap);

                    double delay = sourceFrames[i].DelaySeconds;
                    frameDelays.Add(delay);
                    animatedDurationSeconds += delay;
                }
            }

            long totalBytes = finalFrames.Sum(f => (long)f.ByteCount);
            return new CachedImageFrames(
                finalFrames,
                frameDelays,
                animatedDurationSeconds,
                repeatCount,
                sourceWidth,
                sourceHeight,
                trimOffset,
                totalBytes);
        }
        catch
        {
            foreach (SKBitmap bitmap in finalFrames)
            {
                bitmap.Dispose();
            }

            throw;
        }
        finally
        {
            var disposed = new System.Collections.Generic.HashSet<SKBitmap>();
            foreach (SKBitmap bitmap in scaledBitmaps)
            {
                if (!ownedByFinal.Contains(bitmap) && disposed.Add(bitmap))
                {
                    bitmap.Dispose();
                }
            }

            foreach (ApngFrame frame in sourceFrames)
            {
                if (!ownedByFinal.Contains(frame.Bitmap) && disposed.Add(frame.Bitmap))
                {
                    frame.Bitmap.Dispose();
                }
            }
        }
    }

    internal static SKRectI GetVisibleBounds(SKBitmap bitmap)
    {
        using SKPixmap pixmap = bitmap.PeekPixels();
        ReadOnlySpan<byte> pixels = pixmap.GetPixelSpan();
        int width = pixmap.Width;
        int stride = pixmap.RowBytes;

        int first = pixels.IndexOfAnyExcept((byte)0);
        if (first < 0)
        {
            return SKRectI.Empty;
        }

        int top = first / stride;
        int bottom = pixels.LastIndexOfAnyExcept((byte)0) / stride;

        int left = width;
        var right = 0;
        for (int y = top; y <= bottom; y++)
        {
            ReadOnlySpan<byte> row = pixels.Slice(y * stride, width * 4);
            int rowFirst = row.IndexOfAnyExcept((byte)0);
            if (rowFirst >= 0)
            {
                left = Math.Min(left, rowFirst / 4);
                right = Math.Max(right, row.LastIndexOfAnyExcept((byte)0) / 4);
            }
        }

        return new SKRectI(left, top, right + 1, bottom + 1);
    }

    private static SKBitmap Crop(SKBitmap source, SKRectI rect, SKImageInfo info)
    {
        var cropped = new SKBitmap(info.WithSize(rect.Width, rect.Height));
        using SKPixmap srcPixmap = source.PeekPixels();
        using SKPixmap dstPixmap = cropped.PeekPixels();
        ReadOnlySpan<byte> srcSpan = srcPixmap.GetPixelSpan();
        Span<byte> dstSpan = dstPixmap.GetPixelSpan();
        int rowBytes = rect.Width * 4;
        int srcStride = srcPixmap.RowBytes;
        int dstStride = dstPixmap.RowBytes;

        for (int y = 0; y < rect.Height; y++)
        {
            int srcOffset = (rect.Top + y) * srcStride + rect.Left * 4;
            srcSpan.Slice(srcOffset, rowBytes).CopyTo(dstSpan.Slice(y * dstStride, rowBytes));
        }

        return cropped;
    }

    internal static SKRectI CalculateBounds(
        Resolution squarePixelFrameSize,
        Resolution frameSize,
        int sourceWidth,
        int sourceHeight,
        WatermarkLocation location,
        bool scale,
        double? scaleWidthPercent,
        double? horizontalMarginPercent,
        double? verticalMarginPercent,
        bool placeWithinSourceContent)
    {
        int scaledWidth = sourceWidth;
        int scaledHeight = sourceHeight;
        if (scale)
        {
            scaledWidth = (int)Math.Round((scaleWidthPercent ?? 100) / 100.0 * frameSize.Width);
            double aspectRatio = (double)sourceHeight / sourceWidth;
            scaledHeight = (int)(scaledWidth * aspectRatio);
        }

        (int horizontalMargin, int verticalMargin) = placeWithinSourceContent
            ? SourceContentMargins(
                squarePixelFrameSize,
                frameSize,
                horizontalMarginPercent ?? 0,
                verticalMarginPercent ?? 0)
            : NormalMargins(frameSize, horizontalMarginPercent ?? 0, verticalMarginPercent ?? 0);

        SKPointI position = CalculatePosition(
            location,
            frameSize.Width,
            frameSize.Height,
            scaledWidth,
            scaledHeight,
            horizontalMargin,
            verticalMargin);

        return SKRectI.Create(position.X, position.Y, scaledWidth, scaledHeight);
    }

    private static SKBitmap DecodeFrame(
        SKCodec codec,
        SKImageInfo info,
        int frameIndex,
        int requiredFrame,
        SKBitmap[] decodedFrames)
    {
        var bitmap = new SKBitmap(info);
        var options = new SKCodecOptions(frameIndex);
        if (requiredFrame >= 0)
        {
            // codec draws only changed pixels
            decodedFrames[requiredFrame].GetPixelSpan().CopyTo(bitmap.GetPixelSpan());
            options = new SKCodecOptions(frameIndex, requiredFrame);
        }

        SKCodecResult result = codec.GetPixels(info, bitmap.GetPixels(), options);
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            bitmap.Dispose();
            throw new InvalidOperationException($"Failed to decode image frame {frameIndex}: {result}");
        }

        return bitmap;
    }

    private static SKBitmap Scale(SKBitmap source, SKImageInfo scaledInfo)
    {
        if (source.Width == scaledInfo.Width && source.Height == scaledInfo.Height)
        {
            return source;
        }

        // cubic aliases when shrinking
        SKSamplingOptions sampling = scaledInfo.Width < source.Width
            ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
            : new SKSamplingOptions(SKCubicResampler.Mitchell);

        return source.Resize(scaledInfo, sampling)
               ?? throw new InvalidOperationException("Failed to scale image.");
    }

    protected SKBitmap GetFrameForTimestamp(TimeSpan timestamp)
    {
        IReadOnlyList<SKBitmap> frames = _cachedFrames.Frames;
        if (frames.Count <= 1)
        {
            return frames[0];
        }

        if (_cachedFrames.RepeatCount > 0 &&
            timestamp.TotalSeconds >= _cachedFrames.AnimatedDurationSeconds * _cachedFrames.RepeatCount)
        {
            return frames[^1];
        }

        double currentTime = timestamp.TotalSeconds % _cachedFrames.AnimatedDurationSeconds;

        double frameTime = 0;
        for (var i = 0; i < frames.Count; i++)
        {
            frameTime += _cachedFrames.FrameDelays[i];
            if (currentTime <= frameTime)
            {
                return frames[i];
            }
        }

        return frames[^1];
    }

    private readonly record struct ImageCacheKey(
        string Path,
        long LastWriteTimeUtcTicks,
        long FileLength,
        int FrameWidth,
        bool Scale,
        double? ScaleWidthPercent);

    private sealed class CachedImageFrames(
        IReadOnlyList<SKBitmap> frames,
        IReadOnlyList<double> frameDelays,
        double animatedDurationSeconds,
        ushort repeatCount,
        int sourceWidth,
        int sourceHeight,
        SKPointI trimOffset,
        long totalBytes)
    {
        private int _refCount = 1;

        public IReadOnlyList<SKBitmap> Frames { get; } = frames;
        public IReadOnlyList<double> FrameDelays { get; } = frameDelays;
        public double AnimatedDurationSeconds { get; } = animatedDurationSeconds;
        public ushort RepeatCount { get; } = repeatCount;
        public int SourceWidth { get; } = sourceWidth;
        public int SourceHeight { get; } = sourceHeight;
        public SKPointI TrimOffset { get; } = trimOffset;
        public long TotalBytes { get; } = totalBytes;

        public bool TryAddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                foreach (SKBitmap frame in Frames)
                {
                    frame.Dispose();
                }
            }
        }
    }
}
