using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ErsatzTV.Infrastructure.Streaming.Graphics;

public static class QoiEncoder
{
    private const int HeaderSize = 14;
    private const int EndMarkerSize = 8;

    public static int MaxEncodedSize(int width, int height) => HeaderSize + checked(width * height * 5) + EndMarkerSize;

    public static int EncodeRgba(ReadOnlySpan<byte> rgba, int width, int height, Span<byte> destination)
    {
        int pixelCount = checked(width * height);
        int expectedInputBytes = checked(pixelCount * 4);
        if (rgba.Length < expectedInputBytes)
        {
            throw new ArgumentException($"Expected at least {expectedInputBytes} RGBA bytes, got {rgba.Length}.", nameof(rgba));
        }

        int maxSize = MaxEncodedSize(width, height);
        if (destination.Length < maxSize)
        {
            throw new ArgumentException($"Destination buffer must be at least {maxSize} bytes.", nameof(destination));
        }

        int p = WriteHeader(destination, width, height);

        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(rgba.Slice(0, expectedInputBytes));
        bool swapEndian = !BitConverter.IsLittleEndian;

        Span<uint> index = stackalloc uint[64];
        uint prevRawPx = swapEndian ? 0x000000FFu : 0xFF000000u; // r=0, g=0, b=0, a=255
        byte prevR = 0, prevG = 0, prevB = 0, prevA = 255;

        for (int i = 0; i < pixels.Length; i++)
        {
            uint rawPx = pixels[i];
            if (rawPx == prevRawPx)
            {
                int runLength = pixels.Slice(i).IndexOfAnyExcept(prevRawPx);
                if (runLength < 0)
                {
                    runLength = pixels.Length - i;
                }

                i += runLength - 1;
                while (runLength >= 62)
                {
                    destination[p++] = 0xC0 | 61;
                    runLength -= 62;
                }

                if (runLength > 0)
                {
                    destination[p++] = (byte)(0xC0 | (runLength - 1));
                }

                continue;
            }

            uint px = swapEndian ? BinaryPrimitives.ReverseEndianness(rawPx) : rawPx;
            byte r = (byte)px;
            byte g = (byte)(px >> 8);
            byte b = (byte)(px >> 16);
            byte a = (byte)(px >> 24);

            int indexPos = (r * 3 + g * 5 + b * 7 + a * 11) & 63;
            if (index[indexPos] == px)
            {
                destination[p++] = (byte)indexPos;
            }
            else
            {
                index[indexPos] = px;

                if (a == prevA)
                {
                    int vr = unchecked((sbyte)(r - prevR));
                    int vg = unchecked((sbyte)(g - prevG));
                    int vb = unchecked((sbyte)(b - prevB));
                    int vgR = unchecked((sbyte)(vr - vg));
                    int vgB = unchecked((sbyte)(vb - vg));

                    if (vr > -3 && vr < 2 && vg > -3 && vg < 2 && vb > -3 && vb < 2)
                    {
                        destination[p++] = (byte)(0x40 | ((vr + 2) << 4) | ((vg + 2) << 2) | (vb + 2));
                    }
                    else if (vgR > -9 && vgR < 8 && vg > -33 && vg < 32 && vgB > -9 && vgB < 8)
                    {
                        destination[p++] = (byte)(0x80 | (vg + 32));
                        destination[p++] = (byte)(((vgR + 8) << 4) | (vgB + 8));
                    }
                    else
                    {
                        destination[p++] = 0xFE;
                        destination[p++] = r;
                        destination[p++] = g;
                        destination[p++] = b;
                    }
                }
                else
                {
                    destination[p++] = 0xFF;
                    destination[p++] = r;
                    destination[p++] = g;
                    destination[p++] = b;
                    destination[p++] = a;
                }
            }

            prevRawPx = rawPx;
            prevR = r;
            prevG = g;
            prevB = b;
            prevA = a;
        }

        return WriteEndMarker(destination, p);
    }

    public static byte[] EncodeTransparent(int width, int height)
    {
        int pixelCount = checked(width * height);
        int runPixels = Math.Max(0, pixelCount - 1);
        int runChunks = (runPixels + 61) / 62;
        var output = new byte[HeaderSize + (pixelCount > 0 ? 1 : 0) + runChunks + EndMarkerSize];

        int p = WriteHeader(output, width, height);

        if (pixelCount > 0)
        {
            // index[0] starts at (0,0,0,0), so QOI_OP_INDEX(0) encodes the first transparent pixel
            output[p++] = 0x00;

            int remaining = runPixels;
            while (remaining >= 62)
            {
                output[p++] = 0xC0 | 61;
                remaining -= 62;
            }

            if (remaining > 0)
            {
                output[p++] = (byte)(0xC0 | (remaining - 1));
            }
        }

        WriteEndMarker(output, p);
        return output;
    }

    private static int WriteHeader(Span<byte> destination, int width, int height)
    {
        destination[0] = (byte)'q';
        destination[1] = (byte)'o';
        destination[2] = (byte)'i';
        destination[3] = (byte)'f';
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), (uint)height);
        destination[12] = 4; // RGBA
        destination[13] = 0; // sRGB with linear alpha
        return HeaderSize;
    }

    private static int WriteEndMarker(Span<byte> destination, int offset)
    {
        destination.Slice(offset, 7).Clear();
        destination[offset + 7] = 1;
        return offset + EndMarkerSize;
    }
}
