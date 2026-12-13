using System.Globalization;
using System.IO.Abstractions;
using ErsatzTV.Application.Channels;
using ErsatzTV.Application.FFmpegProfiles;
using ErsatzTV.Core;
using ErsatzTV.Core.Domain;
using ErsatzTV.Core.FFmpeg;
using ErsatzTV.Core.Interfaces.Repositories;
using ErsatzTV.Core.Next;
using ErsatzTV.Core.Next.Config;
using ErsatzTV.FFmpeg;
using Subtitle = ErsatzTV.Core.Next.Config.Subtitle;

namespace ErsatzTV.Application.Streaming;

public class ChannelConfigConverter(IConfigElementRepository configElementRepository, IFileSystem fileSystem)
    : IChannelConfigConverter
{
    public static readonly string ChannelConfigVersion = "https://ersatztv.org/channel/version/0.1.9";

    public async Task<ChannelConfig> ToNext(
        ChannelViewModel channel,
        FFmpegProfileViewModel ffmpegProfile,
        Option<FrameRate> targetFramerate,
        CancellationToken cancellationToken)
    {
        var ffmpeg = new Ffmpeg
        {
            // next only keeps errors, so always pass the folder
            ReportsFolder = FileSystemLayout.FFmpegReportsFolder
        };

        Option<string> ffmpegPath = await configElementRepository.GetValue<string>(
            ConfigElementKey.FFmpegPath,
            cancellationToken);

        foreach (string path in ffmpegPath)
        {
            ffmpeg.FfmpegPath = path;
        }

        Option<string> ffprobePath = await configElementRepository.GetValue<string>(
            ConfigElementKey.FFprobePath,
            cancellationToken);

        foreach (string path in ffprobePath)
        {
            ffmpeg.FfprobePath = path;
        }

        // Option<bool> maybeSaveReports = await configElementRepository.GetValue<bool>(
        //     ConfigElementKey.FFmpegSaveReports,
        //     cancellationToken);

        bool audioCopy = ffmpegProfile.AudioFormat is FFmpegProfileAudioFormat.Copy;
        bool videoCopy = ffmpegProfile.VideoFormat is FFmpegProfileVideoFormat.Copy;

        // next transcodes items that it cannot copy, so copy profiles also need transcode settings
        var audioNormalization = new Audio
        {
            Mode = audioCopy ? StreamMode.Copy : StreamMode.Transcode,
            Format = ffmpegProfile.AudioFormat switch
            {
                FFmpegProfileAudioFormat.Ac3 => AudioFormat.Ac3,
                _ => AudioFormat.Aac
            },
            BitrateKbps = ffmpegProfile.AudioBitrate,
            BufferKbps = ffmpegProfile.AudioBufferSize,
            Channels = ffmpegProfile.AudioChannels,
            SampleRateHz = ffmpegProfile.AudioSampleRate * 1000
        };

        // next rejects loudness normalization with audio copy
        if (!audioCopy && ffmpegProfile.NormalizeLoudnessMode is NormalizeLoudnessMode.LoudNorm)
        {
            audioNormalization.NormalizeLoudness = true;
            audioNormalization.Loudness = new LoudnessClass
            {
                IntegratedTarget = ffmpegProfile.TargetLoudness
            };
        }

        string tonemapAlgorithm = ffmpegProfile.TonemapAlgorithm switch
        {
            FFmpegProfileTonemapAlgorithm.Clip => "clip",
            FFmpegProfileTonemapAlgorithm.Gamma => "gamma",
            FFmpegProfileTonemapAlgorithm.Reinhard => "reinhard",
            FFmpegProfileTonemapAlgorithm.Mobius => "mobius",
            FFmpegProfileTonemapAlgorithm.Hable => "hable",
            _ => "linear"
        };

        var videoNormalization = new Video
        {
            Mode = videoCopy ? StreamMode.Copy : StreamMode.Transcode,
            Format = NextHardware.ToNextVideoFormat(ffmpegProfile.VideoFormat),
            BitDepth = NextHardware.ToNextBitDepth(ffmpegProfile.VideoFormat, ffmpegProfile.BitDepth),
            Accel = NextHardware.ToNextAccel(ffmpegProfile.HardwareAcceleration),
            Height = ffmpegProfile.Resolution.Height,
            Width = ffmpegProfile.Resolution.Width,
            BitrateKbps = ffmpegProfile.VideoBitrate,
            BufferKbps = ffmpegProfile.VideoBufferSize,
            ScalingMode = ffmpegProfile.ScalingBehavior switch
            {
                ScalingBehavior.Stretch => ScalingMode.Stretch,
                ScalingBehavior.Crop => ScalingMode.Crop,
                _ => ScalingMode.ScaleAndPad
            },
            Deinterlace = ffmpegProfile.DeinterlaceVideo,
            BFrames = ffmpegProfile.AllowBFrames,
            Filters = new Filters
            {
                Tonemap = new TonemapClass
                {
                    Tonemap = tonemapAlgorithm
                },
                TonemapOpencl = new TonemapOpenclClass
                {
                    Tonemap = tonemapAlgorithm
                },
                Libplacebo = new LibplaceboClass
                {
                    Tonemapping = tonemapAlgorithm
                }
            },
            VaapiDevice = ffmpegProfile.VaapiDevice,
            VaapiDriver = NextHardware.ToNextVaapiDriver(ffmpegProfile.VaapiDriver)
        };

        foreach (string frameRate in targetFramerate.Bind(ToNextFrameRate))
        {
            videoNormalization.FrameRate = frameRate;
        }

        var subtitleNormalization = new Subtitle
        {
            Mode = channel.NextEngineTextSubtitleMode switch
            {
                NextEngineTextSubtitleMode.Convert => SubtitleMode.Convert,
                _ => SubtitleMode.Burn
            },
            FontsFolder = FileSystemLayout.FontsCacheFolder
        };

        string playoutFolder = fileSystem.Path.Combine(FileSystemLayout.NextPlayoutsFolder, channel.Number, "current");

        Session session = await ToNextSession(channel, cancellationToken);

        return new ChannelConfig
        {
            Version = ChannelConfigVersion,
            Playout = new Core.Next.Config.Playout
            {
                Folder = playoutFolder
            },
            Ffmpeg = ffmpeg,
            Normalization = new Normalization
            {
                Audio = audioNormalization,
                Video = videoNormalization,
                Subtitle = subtitleNormalization
            },
            Fallback = new Fallback
            {
                ShowError = true,
                BackgroundImage = BackgroundImagePath()
            },
            Session = session,
            Cache = new Cache
            {
                Folder = FileSystemLayout.NextCacheFolder
            }
        };
    }

    private const int NextDefaultReadySegmentCount = 3;
    private const int NextMaxReadySegmentCount = 10;

    private async Task<Session> ToNextSession(ChannelViewModel channel, CancellationToken cancellationToken)
    {
        var session = new Session();

        if (channel.IdleBehavior is ChannelIdleBehavior.KeepRunning)
        {
            // next treats 0 as never idle
            session.IdleTimeoutSeconds = 0;
        }
        else
        {
            session.IdleTimeoutSeconds = await configElementRepository
                .GetValue<int>(ConfigElementKey.FFmpegSegmenterTimeout, cancellationToken)
                .IfNoneAsync(60);
        }

        // legacy defaults to 1; players start 3 segments from the live edge, so fewer only
        // shrinks the starting buffer. Only honor requests for more than next's default
        int initialSegmentCount = await configElementRepository
            .GetValue<int>(ConfigElementKey.FFmpegInitialSegmentCount, cancellationToken)
            .IfNoneAsync(1);
        if (initialSegmentCount > NextDefaultReadySegmentCount)
        {
            session.ReadySegmentCount = Math.Min(initialSegmentCount, NextMaxReadySegmentCount);
        }

        return session;
    }

    // matches the legacy offline screen, which uses a custom background.png when present
    private string BackgroundImagePath()
    {
        string custom = fileSystem.Path.Combine(FileSystemLayout.ResourcesCacheFolder, "background.png");
        return fileSystem.File.Exists(custom)
            ? custom
            : fileSystem.Path.Combine(FileSystemLayout.ResourcesCacheFolder, "_background.png");
    }

    private const int MaxNextFrameRate = 240;

    // reject decimals
    public static Option<string> ToNextFrameRate(FrameRate frameRate)
    {
        string value = frameRate.RFrameRate.Trim();

        string[] parts = value.Split('/');
        if (parts.Length <= 2 && parts.All(p => p.Length > 0 && p.All(char.IsAsciiDigit)))
        {
            if (!long.TryParse(parts[0], out long num) ||
                !long.TryParse(parts.Length == 2 ? parts[1] : "1", out long den) ||
                num == 0 || den == 0 || num < den || num > den * MaxNextFrameRate)
            {
                return Option<string>.None;
            }

            return value;
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double rate) ||
            rate < 1 || rate > MaxNextFrameRate)
        {
            return Option<string>.None;
        }

        double integer = Math.Round(rate);
        if (Math.Abs(rate - integer) < 0.001)
        {
            return ((long)integer).ToString(CultureInfo.InvariantCulture);
        }

        double ntsc = Math.Round(rate * 1.001);
        if (Math.Abs(rate * 1.001 - ntsc) < 0.005)
        {
            return $"{(long)ntsc * 1000}/1001";
        }

        return $"{(long)Math.Round(rate * 1000)}/1000";
    }
}
