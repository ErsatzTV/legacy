using System.Buffers.Binary;
using ErsatzTV.Infrastructure.Streaming.Graphics;
using NUnit.Framework;
using Shouldly;

namespace ErsatzTV.Infrastructure.Tests.Streaming;

[TestFixture]
public class QoiEncoderTests
{
    [Test]
    public void EncodeTransparent_matches_EncodeRgba_of_zero_buffer()
    {
        const int width = 129;
        const int height = 73;

        var rgba = new byte[width * height * 4];
        var encoded = new byte[QoiEncoder.MaxEncodedSize(width, height)];
        int length = QoiEncoder.EncodeRgba(rgba, width, height, encoded);

        byte[] transparent = QoiEncoder.EncodeTransparent(width, height);

        transparent.ShouldBe(encoded.AsSpan(0, length).ToArray());
        DecodeQoi(transparent).ShouldBe(rgba);
    }

    [Test]
    public void EncodeRgba_round_trips_all_opcodes_and_wraparound()
    {
        const int width = 32;
        const int height = 16;
        var rgba = new byte[width * height * 4];
        var rng = new Random(42);

        // mix runs, small diffs, luma diffs, wraparound values, alpha transitions, and random pixels
        int i = 0;
        void Put(byte r, byte g, byte b, byte a)
        {
            rgba[i++] = r;
            rgba[i++] = g;
            rgba[i++] = b;
            rgba[i++] = a;
        }

        // initial run matching prev (0,0,0,255)
        for (int k = 0; k < 70; k++) Put(0, 0, 0, 255);
        // wraparound diff: 0 -> 255 (-1)
        Put(255, 254, 1, 255);
        // small diff
        Put(254, 255, 0, 255);
        // luma diff
        Put(230, 240, 242, 255);
        // full rgb
        Put(10, 200, 50, 255);
        // full rgba (alpha change)
        Put(10, 200, 50, 128);
        // index hit on earlier pixel
        Put(255, 254, 1, 255);
        // transparent run
        for (int k = 0; k < 130; k++) Put(0, 0, 0, 0);
        // fill remainder with pseudo-random pixels
        while (i < rgba.Length)
        {
            rgba[i++] = (byte)rng.Next(256);
        }

        var encoded = new byte[QoiEncoder.MaxEncodedSize(width, height)];
        int length = QoiEncoder.EncodeRgba(rgba, width, height, encoded);

        byte[] decoded = DecodeQoi(encoded.AsSpan(0, length));
        decoded.ShouldBe(rgba);
    }

    [Test]
    public void EncodeRgba_round_trips_single_pixel()
    {
        byte[] rgba = [12, 34, 56, 78];
        var encoded = new byte[QoiEncoder.MaxEncodedSize(1, 1)];
        int length = QoiEncoder.EncodeRgba(rgba, 1, 1, encoded);

        DecodeQoi(encoded.AsSpan(0, length)).ShouldBe(rgba);
    }

    private static byte[] DecodeQoi(ReadOnlySpan<byte> qoi)
    {
        qoi.Length.ShouldBeGreaterThanOrEqualTo(22);
        qoi[0].ShouldBe((byte)'q');
        qoi[1].ShouldBe((byte)'o');
        qoi[2].ShouldBe((byte)'i');
        qoi[3].ShouldBe((byte)'f');

        int width = (int)BinaryPrimitives.ReadUInt32BigEndian(qoi.Slice(4, 4));
        int height = (int)BinaryPrimitives.ReadUInt32BigEndian(qoi.Slice(8, 4));
        qoi[12].ShouldBe((byte)4);

        var output = new byte[width * height * 4];
        Span<uint> index = stackalloc uint[64];
        byte r = 0, g = 0, b = 0, a = 255;
        int p = 14;
        int end = qoi.Length - 8;
        int run = 0;

        for (int offset = 0; offset < output.Length; offset += 4)
        {
            if (run > 0)
            {
                run--;
            }
            else if (p < end)
            {
                byte b1 = qoi[p++];
                if (b1 == 0xFE)
                {
                    r = qoi[p++];
                    g = qoi[p++];
                    b = qoi[p++];
                }
                else if (b1 == 0xFF)
                {
                    r = qoi[p++];
                    g = qoi[p++];
                    b = qoi[p++];
                    a = qoi[p++];
                }
                else if ((b1 & 0xC0) == 0x00)
                {
                    uint px = index[b1];
                    r = (byte)px;
                    g = (byte)(px >> 8);
                    b = (byte)(px >> 16);
                    a = (byte)(px >> 24);
                }
                else if ((b1 & 0xC0) == 0x40)
                {
                    r = unchecked((byte)(r + ((b1 >> 4) & 0x03) - 2));
                    g = unchecked((byte)(g + ((b1 >> 2) & 0x03) - 2));
                    b = unchecked((byte)(b + (b1 & 0x03) - 2));
                }
                else if ((b1 & 0xC0) == 0x80)
                {
                    byte b2 = qoi[p++];
                    int vg = (b1 & 0x3F) - 32;
                    r = unchecked((byte)(r + vg - 8 + ((b2 >> 4) & 0x0F)));
                    g = unchecked((byte)(g + vg));
                    b = unchecked((byte)(b + vg - 8 + (b2 & 0x0F)));
                }
                else
                {
                    run = b1 & 0x3F;
                }

                int indexPos = (r * 3 + g * 5 + b * 7 + a * 11) & 63;
                index[indexPos] = (uint)(r | (g << 8) | (b << 16) | (a << 24));
            }

            output[offset] = r;
            output[offset + 1] = g;
            output[offset + 2] = b;
            output[offset + 3] = a;
        }

        // verify 8-byte end marker
        p.ShouldBe(end);
        for (int k = 0; k < 7; k++) qoi[end + k].ShouldBe((byte)0);
        qoi[end + 7].ShouldBe((byte)1);

        return output;
    }
}
