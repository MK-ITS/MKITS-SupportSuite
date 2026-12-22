// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Buffers.Binary;

namespace MKITS.SupportSuite.Common.Imaging;

/// <summary>
/// Reads the image size from a JPEG header without decoding it. A frame of a few hundred bytes can declare 65535 × 65535
/// pixels – 16 GiB once decoded – so the viewers check the size first and drop what no monitor sends; the agent service
/// checks recording stills from the user's session the same way. The same rules as <c>jpeg.ts</c> in the browser viewer.
/// </summary>
public static class JpegHeader
{
    /// <summary>Longest side accepted.</summary>
    public const int MaxSide = 16384;

    /// <summary>
    /// Most pixels accepted: 64 megapixels (256 MiB decoded), about twice an 8K monitor, enough for a Wayland desktop
    /// that shares the whole workspace as one stream.
    /// </summary>
    public const long MaxPixels = 64L * 1024 * 1024;

    /// <summary>Whether <paramref name="jpeg"/> has a readable header and a size within <see cref="MaxSide"/> and <see cref="MaxPixels"/>.</summary>
    public static bool IsAcceptable(ReadOnlySpan<byte> jpeg) =>
        TryReadSize(jpeg, out var width, out var height)
        && width <= MaxSide && height <= MaxSide && (long)width * height <= MaxPixels;

    /// <summary>The size from the first start-of-frame segment; <c>false</c> if the header is broken or has none.</summary>
    public static bool TryReadSize(ReadOnlySpan<byte> jpeg, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            return false;
        }

        var position = 2;
        while (position + 4 <= jpeg.Length)
        {
            if (jpeg[position] != 0xFF)
            {
                return false;
            }

            var marker = jpeg[position + 1];
            if (marker == 0xFF)
            {
                position++; // fill byte
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                position += 2; // no length
                continue;
            }

            if (marker is 0xD9 or 0xDA)
            {
                return false; // end of image or start of scan before any frame header
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(position + 2)..]);
            if (length < 2)
            {
                return false;
            }

            if (IsStartOfFrame(marker))
            {
                // Length, precision (1), height (2), width (2).
                if (length < 7 || position + 9 > jpeg.Length)
                {
                    return false;
                }

                height = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(position + 5)..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(position + 7)..]);
                return width > 0 && height > 0; // a height of 0 (set later by a DNL segment) is not used by any encoder we talk to
            }

            position += 2 + length;
        }

        return false;
    }

    /// <summary>SOF0–SOF15 except DHT (C4), JPG (C8) and DAC (CC).</summary>
    private static bool IsStartOfFrame(byte marker) => marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC);
}
