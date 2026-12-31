using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace LocalExile.Editor.Core.Services;

public sealed record WwiseChunkInfo(string Tag, uint SizeBytes, int Offset);

public sealed record WwiseDidxEntry(uint MediaId, uint Offset, uint SizeBytes);

public sealed record WwiseBankInfo(
    bool IsValid,
    uint BankVersion,
    uint SoundBankId,
    IReadOnlyList<WwiseChunkInfo> Chunks,
    IReadOnlyList<WwiseDidxEntry> MediaEntries,
    uint HircObjectCount,
    int SizeBytes,
    string Summary);

public sealed record WwiseWemInfo(
    bool IsValid,
    ushort FormatTag,
    string CodecName,
    ushort Channels,
    uint SampleRate,
    uint AverageBytesPerSecond,
    ushort BitsPerSample,
    uint DataChunkBytes,
    double EstimatedDurationSeconds,
    int SizeBytes,
    string Summary);

/// <summary>
/// Binary header inspector for Audiokinetic Wwise <c>.bnk</c> SoundBanks and <c>.wem</c> Encoded Media files.
/// </summary>
public static class WwiseAudioInspector
{
    public static WwiseBankInfo InspectBank(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 16)
        {
            return new WwiseBankInfo(false, 0, 0, [], [], 0, bytes.Length, "Invalid Wwise .bnk (file too small).");
        }

        string firstTag = Encoding.ASCII.GetString(bytes[..4]);
        if (firstTag != "BKHD")
        {
            return new WwiseBankInfo(false, 0, 0, [], [], 0, bytes.Length, $"Invalid Wwise .bnk (expected 'BKHD' header, got '{firstTag}').");
        }

        var chunks = new List<WwiseChunkInfo>();
        var mediaEntries = new List<WwiseDidxEntry>();
        uint bankVersion = 0;
        uint bankId = 0;
        uint hircCount = 0;

        int pos = 0;
        while (pos + 8 <= bytes.Length)
        {
            string tag = Encoding.ASCII.GetString(bytes.Slice(pos, 4));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4));
            int payloadStart = pos + 8;
            if (payloadStart + (long)size > bytes.Length)
            {
                chunks.Add(new WwiseChunkInfo(tag, size, pos));
                break;
            }

            chunks.Add(new WwiseChunkInfo(tag, size, pos));
            ReadOnlySpan<byte> payload = bytes.Slice(payloadStart, (int)size);

            if (tag == "BKHD" && payload.Length >= 8)
            {
                bankVersion = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
                bankId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(4, 4));
            }
            else if (tag == "DIDX")
            {
                int entryCount = payload.Length / 12;
                for (int i = 0; i < entryCount; i++)
                {
                    int off = i * 12;
                    uint mediaId = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(off, 4));
                    uint mediaOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(off + 4, 4));
                    uint mediaSize = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(off + 8, 4));
                    mediaEntries.Add(new WwiseDidxEntry(mediaId, mediaOffset, mediaSize));
                }
            }
            else if (tag == "HIRC" && payload.Length >= 4)
            {
                hircCount = BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]);
            }

            pos = payloadStart + (int)size;
        }

        string summary = $"Wwise SoundBank (.bnk)  •  v{bankVersion}  •  BankID=0x{bankId:X8}  •  {chunks.Count} chunk(s)  •  {mediaEntries.Count} embedded WEM(s)  •  {hircCount} HIRC object(s)  •  {bytes.Length:N0} bytes";
        return new WwiseBankInfo(true, bankVersion, bankId, chunks, mediaEntries, hircCount, bytes.Length, summary);
    }

    public static WwiseWemInfo InspectWem(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 20
            || Encoding.ASCII.GetString(bytes[..4]) != "RIFF"
            || Encoding.ASCII.GetString(bytes.Slice(8, 4)) != "WAVE")
        {
            return new WwiseWemInfo(false, 0, "Unknown", 0, 0, 0, 0, 0, 0, bytes.Length, "Invalid Wwise .wem (missing RIFF/WAVE header).");
        }

        ushort formatTag = 0;
        ushort channels = 0;
        uint sampleRate = 0;
        uint avgBytesPerSec = 0;
        ushort bitsPerSample = 0;
        uint dataBytes = 0;
        bool hasFmt = false;

        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            string tag = Encoding.ASCII.GetString(bytes.Slice(pos, 4));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4));
            int payloadStart = pos + 8;
            int available = (int)Math.Min(size, (uint)Math.Max(0, bytes.Length - payloadStart));

            if (tag == "fmt " && available >= 16)
            {
                hasFmt = true;
                ReadOnlySpan<byte> fmt = bytes.Slice(payloadStart, available);
                formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt[..2]);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(2, 2));
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(fmt.Slice(4, 4));
                avgBytesPerSec = BinaryPrimitives.ReadUInt32LittleEndian(fmt.Slice(8, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(14, 2));
            }
            else if (tag == "data")
            {
                dataBytes = size;
            }

            long next = payloadStart + (long)size + (size % 2);
            if (next <= pos || next > bytes.Length)
            {
                break;
            }

            pos = (int)next;
        }

        if (!hasFmt)
        {
            return new WwiseWemInfo(false, 0, "Unknown", 0, 0, 0, 0, dataBytes, 0, bytes.Length, "Invalid Wwise .wem (missing 'fmt ' chunk).");
        }

        string codec = formatTag switch
        {
            0x0001 => "PCM",
            0x0002 => "ADPCM",
            0x8311 => "Wwise IMA ADPCM",
            0xFFFF => "Wwise Vorbis",
            0x3041 => "Wwise Opus",
            0xFFFE => "WAVEFORMATEXTENSIBLE",
            _ => $"Format 0x{formatTag:X4}",
        };

        double duration = avgBytesPerSec > 0 && dataBytes > 0
            ? (double)dataBytes / avgBytesPerSec
            : 0.0;

        string summary = $"Wwise Media (.wem)  •  {codec}  •  {channels}ch  •  {sampleRate:N0} Hz  •  {duration.ToString("0.00", CultureInfo.InvariantCulture)}s  •  {bytes.Length:N0} bytes";
        return new WwiseWemInfo(true, formatTag, codec, channels, sampleRate, avgBytesPerSec, bitsPerSample, dataBytes, duration, bytes.Length, summary);
    }
}
