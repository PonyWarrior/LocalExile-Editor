using System.Buffers.Binary;
using System.IO.Compression;

namespace LocalExile.Editor.Core.Services;

public enum DdsChannelMode
{
    Rgba,
    Rgb,
    R,
    G,
    B,
    A,
}

public sealed record DdsMipLevelInfo(
    int Level,
    uint Width,
    uint Height,
    int ByteOffset,
    int ByteSize);

public sealed record DdsDetailedInfo(
    DdsHeaderInfo Header,
    bool HasAlphaChannel,
    IReadOnlyList<string> AvailableChannels,
    IReadOnlyList<DdsMipLevelInfo> MipLevels,
    int PixelDataOffset);

/// <summary>
/// Detailed DDS mipmap/channel inspection and zero-dependency RGBA-to-PNG export helper.
/// </summary>
public static class DdsInspectionService
{
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static DdsDetailedInfo Inspect(ReadOnlySpan<byte> bytes)
    {
        DdsHeaderInfo header = AssetPreviewMetadataService.ParseDdsHeader(bytes);
        if (!header.IsValid)
        {
            return new DdsDetailedInfo(header, false, [], [], 0);
        }

        int dataOffset = string.Equals(header.FourCc, "DX10", StringComparison.Ordinal) ? 148 : 128;
        bool hasAlpha = DetermineHasAlpha(header);
        string[] channels = hasAlpha ? ["RGBA", "RGB", "R", "G", "B", "A"] : ["RGB", "R", "G", "B"];

        var mips = new List<DdsMipLevelInfo>((int)Math.Min(header.MipCount, 32));
        uint w = Math.Max(1u, header.Width);
        uint h = Math.Max(1u, header.Height);
        int offset = dataOffset;

        for (int level = 0; level < header.MipCount && level < 32; level++)
        {
            int mipSize = ComputeMipByteSize(header, w, h);
            mips.Add(new DdsMipLevelInfo(level, w, h, offset, mipSize));
            offset += mipSize;
            w = Math.Max(1u, w >> 1);
            h = Math.Max(1u, h >> 1);
        }

        return new DdsDetailedInfo(header, hasAlpha, channels, mips, dataOffset);
    }

    /// <summary>
    /// Isolates a specific RGBA channel or strips alpha from an RGBA8 pixel buffer.
    /// </summary>
    public static byte[] ExtractChannelRgba(ReadOnlySpan<byte> rgbaPixels, int width, int height, DdsChannelMode mode)
    {
        int expected = checked(width * height * 4);
        if (rgbaPixels.Length < expected)
        {
            throw new ArgumentException($"RGBA buffer length ({rgbaPixels.Length}) is smaller than {expected} bytes ({width}x{height}x4).", nameof(rgbaPixels));
        }

        byte[] output = new byte[expected];
        for (int i = 0; i < expected; i += 4)
        {
            byte r = rgbaPixels[i];
            byte g = rgbaPixels[i + 1];
            byte b = rgbaPixels[i + 2];
            byte a = rgbaPixels[i + 3];

            switch (mode)
            {
                case DdsChannelMode.Rgba:
                    output[i] = r; output[i + 1] = g; output[i + 2] = b; output[i + 3] = a;
                    break;
                case DdsChannelMode.Rgb:
                    output[i] = r; output[i + 1] = g; output[i + 2] = b; output[i + 3] = 255;
                    break;
                case DdsChannelMode.R:
                    output[i] = r; output[i + 1] = r; output[i + 2] = r; output[i + 3] = 255;
                    break;
                case DdsChannelMode.G:
                    output[i] = g; output[i + 1] = g; output[i + 2] = g; output[i + 3] = 255;
                    break;
                case DdsChannelMode.B:
                    output[i] = b; output[i + 1] = b; output[i + 2] = b; output[i + 3] = 255;
                    break;
                case DdsChannelMode.A:
                    output[i] = a; output[i + 1] = a; output[i + 2] = a; output[i + 3] = 255;
                    break;
            }
        }

        return output;
    }

    /// <summary>
    /// Exports an uncompressed 32-bit RGBA/BGRA DDS mip level directly to a valid PNG byte array.
    /// Returns <c>null</c> for block-compressed DDS formats (which should be decoded to RGBA8 first).
    /// </summary>
    public static byte[]? TryExportUncompressedDdsToPng(
        ReadOnlySpan<byte> ddsBytes,
        DdsChannelMode channelMode = DdsChannelMode.Rgba,
        int mipLevel = 0)
    {
        DdsDetailedInfo info = Inspect(ddsBytes);
        if (!info.Header.IsValid || mipLevel < 0 || mipLevel >= info.MipLevels.Count)
        {
            return null;
        }

        bool isRgba = info.Header.DxgiFormat is 28 or 29
            || (info.Header.FourCc is null && info.Header.FormatName.Contains("32-bit", StringComparison.OrdinalIgnoreCase));
        bool isBgra = info.Header.DxgiFormat is 87 or 91;
        if (!isRgba && !isBgra)
        {
            return null;
        }

        DdsMipLevelInfo mip = info.MipLevels[mipLevel];
        if (mip.ByteOffset + mip.ByteSize > ddsBytes.Length)
        {
            return null;
        }

        ReadOnlySpan<byte> src = ddsBytes.Slice(mip.ByteOffset, mip.ByteSize);
        byte[] rgba = new byte[mip.ByteSize];
        if (isBgra)
        {
            for (int i = 0; i < mip.ByteSize; i += 4)
            {
                rgba[i] = src[i + 2];
                rgba[i + 1] = src[i + 1];
                rgba[i + 2] = src[i];
                rgba[i + 3] = src[i + 3];
            }
        }
        else
        {
            src.CopyTo(rgba);
        }

        byte[] filtered = channelMode == DdsChannelMode.Rgba
            ? rgba
            : ExtractChannelRgba(rgba, (int)mip.Width, (int)mip.Height, channelMode);

        return EncodeRgbaToPng(filtered, (int)mip.Width, (int)mip.Height);
    }

    /// <summary>Encodes an RGBA8 pixel buffer into a spec-compliant PNG image (IHDR + zlib IDAT + IEND).</summary>
    public static byte[] EncodeRgbaToPng(ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
        }

        int stride = checked(width * 4);
        if (rgbaPixels.Length < checked(stride * height))
        {
            throw new ArgumentException("RGBA pixel buffer is too small for the specified dimensions.", nameof(rgbaPixels));
        }

        using var ms = new MemoryStream();
        // PNG signature
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        // IHDR
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(ms, "IHDR", ihdr);

        // Scanlines (filter byte 0 per row) compressed with ZLibStream
        byte[] rawScanlines = new byte[(stride + 1) * height];
        for (int y = 0; y < height; y++)
        {
            int dstRow = y * (stride + 1);
            rawScanlines[dstRow] = 0; // None filter
            rgbaPixels.Slice(y * stride, stride).CopyTo(rawScanlines.AsSpan(dstRow + 1, stride));
        }

        byte[] idatPayload;
        using (var zlibOut = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zlibOut, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(rawScanlines, 0, rawScanlines.Length);
            }

            idatPayload = zlibOut.ToArray();
        }

        WritePngChunk(ms, "IDAT", idatPayload);
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static bool DetermineHasAlpha(DdsHeaderInfo header)
    {
        if (header.DxgiFormat is 70 or 71 or 72 or 73 or 74 or 75 or 76 or 77 or 78 or 97 or 98 or 99 or 28 or 29 or 87 or 91)
        {
            return true;
        }

        return header.FourCc is "DXT1" or "DXT3" or "DXT5"
            || (header.FourCc is null && header.FormatName.Contains("32-bit", StringComparison.OrdinalIgnoreCase));
    }

    private static int ComputeMipByteSize(DdsHeaderInfo header, uint width, uint height)
    {
        if (header.FourCc is "DXT1" || header.DxgiFormat is 70 or 71 or 72 or 79 or 80 or 81)
        {
            return (int)(Math.Max(1u, (width + 3) / 4) * Math.Max(1u, (height + 3) / 4) * 8u);
        }

        if (header.FourCc is "DXT3" or "DXT5" || header.DxgiFormat is 73 or 74 or 75 or 76 or 77 or 78 or 82 or 83 or 84 or 94 or 95 or 96 or 97 or 98 or 99)
        {
            return (int)(Math.Max(1u, (width + 3) / 4) * Math.Max(1u, (height + 3) / 4) * 16u);
        }

        return checked((int)(width * height * 4u));
    }

    private static void WritePngChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)data.Length);
        stream.Write(lenBytes);

        byte[] typeBytes = [(byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3]];
        stream.Write(typeBytes);
        stream.Write(data);

        uint crc = ComputeCrc32(typeBytes, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> typeBytes, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFF_FFFFu;
        foreach (byte b in typeBytes) crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (byte b in data) crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFF_FFFFu;
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB8_8320u ^ (c >> 1) : (c >> 1);
            }

            table[n] = c;
        }

        return table;
    }
}
