namespace ErsatzTV.FFmpeg.GlobalOption;

public class StandardFormatFlags(bool ignoreDts = true) : GlobalOption
{
    public override string[] GlobalOptions =>
        ignoreDts
            ? ["-fflags", "+genpts+discardcorrupt+igndts"]
            : ["-fflags", "+genpts+discardcorrupt"];
}
