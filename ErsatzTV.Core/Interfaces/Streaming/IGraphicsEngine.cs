using System.IO.Pipelines;

namespace ErsatzTV.Core.Interfaces.Streaming;

public enum GraphicsOutputFormat
{
    RawBgra,
    QoiRgba
}

public interface IGraphicsEngine
{
    Task Run(
        GraphicsEngineContext context,
        PipeWriter pipeWriter,
        CancellationToken cancellationToken,
        GraphicsOutputFormat outputFormat = GraphicsOutputFormat.RawBgra);
}
