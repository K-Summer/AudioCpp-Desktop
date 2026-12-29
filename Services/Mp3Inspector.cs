using System.Buffers.Binary;
using System.Text;

namespace AudioCppDesktop.Services;

public sealed record Mp3AudioInfo(
    string MpegVersion,
    int Layer,
    int BitrateKbps,
    int SampleRateHz,
    int Channels,
    double DurationSeconds,
    bool IsVbr,
    bool HasId3v2,
    string Title,
    string Artist,
    string Album)
{
    public string ChannelText => Channels == 1 ? "mono" : "stereo";

    public bool IsSupportedProfile =>
        Layer == 3
        && SampleRateHz is >= 8000 and <= 48000
        && BitrateKbps is >= 8 and <= 320
        && Channels is 1 or 2;

    public string Summary =>
        $"{MpegVersion} Layer III, {BitrateKbps} kbps{(IsVbr ? " VBR" : string.Empty)}, " +
        $"{SampleRateHz} Hz, {ChannelText}, {DurationSeconds:F2} s";
}

/// <summary>
/// 轻量 MP3 元数据与帧头解析器（无第三方依赖）：
/// 支持 ID3v2.2/2.3/2.4 文本标签（标题/歌手/专辑）、ID3v1 跳过、
/// MPEG-1/2/2.5 Layer III 帧头解析、CBR 时长估算以及 Xing/Info VBR 头帧数时长计算。
/// </summary>
public static class Mp3Inspector
{
    private static readonly int[] BitrateTableMpeg1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
    private static readonly int[] BitrateTableMpeg2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
    private static readonly int[] SampleRateMpeg1 = [44100, 48000, 32000];
    private static readonly int[] SampleRateMpeg2 = [22050, 24000, 16000];
    private static readonly int[] SampleRateMpeg25 = [11025, 12000, 8000];

    public static bool TryParse(byte[] data, out Mp3AudioInfo? info)
    {
        return TryParse(data.AsSpan(), out info);
    }

    public static bool TryParse(ReadOnlySpan<byte> data, out Mp3AudioInfo? info)
    {
        info = null;
        if (data.Length < 4) return false;

        var title = string.Empty;
        var artist = string.Empty;
        var album = string.Empty;
        var hasId3v2 = false;
        var audioStartHint = 0;

        if (data.Length >= 10
            && data[0] == (byte)'I' && data[1] == (byte)'D' && data[2] == (byte)'3'
            && data[3] is >= 2 and <= 4)
        {
            hasId3v2 = true;
            var major = data[3];
            var flags = data[5];
            var tagSize = ReadSyncSafe(data.Slice(6, 4));
            var tagEnd = 10 + tagSize + ((flags & 0x10) != 0 ? 10 : 0);
            if (tagEnd > data.Length) tagEnd = data.Length;
            audioStartHint = tagEnd;
            ParseId3v2Frames(data, major, tagEnd, ref title, ref artist, ref album);
        }

        // 从 ID3v2 之后扫描首个有效的 Layer III 帧头
        var scanStart = Math.Max(audioStartHint, 0);
        var frameStart = -1;
        var versionBits = 0;
        var bitrateIndex = 0;
        var sampleRateIndex = 0;
        var channelMode = 0;

        for (var i = scanStart; i + 4 <= data.Length; i++)
        {
            if (data[i] != 0xFF || (data[i + 1] & 0xE0) != 0xE0) continue;
            var ver = (data[i + 1] >> 3) & 0x03;
            var layer = (data[i + 1] >> 1) & 0x03;
            if (ver == 1 || layer != 1) continue; // 仅识别 MPEG-1/2/2.5 Layer III

            var brIdx = (data[i + 2] >> 4) & 0x0F;
            var srIdx = (data[i + 2] >> 2) & 0x03;
            if (brIdx is 0 or 15 || srIdx == 3) continue;

            var paddedSampleRate = GetSampleRate(ver, srIdx);
            var bitrate = GetBitrate(ver, brIdx);
            if (paddedSampleRate <= 0 || bitrate <= 0) continue;

            var channels = ((data[i + 3] >> 6) & 0x03) == 3 ? 1 : 2;
            var frameLength = GetFrameLength(ver, bitrate, paddedSampleRate, (data[i + 2] >> 1) & 0x01);
            if (frameLength < 4 || i + frameLength > data.Length) continue;

            frameStart = i;
            versionBits = ver;
            bitrateIndex = brIdx;
            sampleRateIndex = srIdx;
            channelMode = (data[i + 3] >> 6) & 0x03;
            break;
        }

        if (frameStart < 0) return false;

        var mpegVersion = versionBits switch
        {
            3 => "MPEG-1",
            2 => "MPEG-2",
            _ => "MPEG-2.5"
        };
        var bitrateKbps = GetBitrate(versionBits, bitrateIndex);
        var sampleRate = GetSampleRate(versionBits, sampleRateIndex);
        var channelsCount = channelMode == 3 ? 1 : 2;
        var samplesPerFrame = versionBits == 3 ? 1152 : 576;
        var isVbr = false;
        var duration = 0d;

        // Xing / Info 头位于第一帧的边信息之后，可直接提供总帧数（VBRI 暂不解析）
        var sideInfoSize = versionBits == 3 ? (channelsCount == 1 ? 17 : 32) : (channelsCount == 1 ? 9 : 17);
        var xingPos = frameStart + 4 + sideInfoSize;
        if (xingPos + 8 <= data.Length)
        {
            var tag = Encoding.ASCII.GetString(data.Slice(xingPos, 4));
            if (tag is "Xing" or "Info")
            {
                var xingFlags = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(xingPos + 4, 4));
                var p = xingPos + 8;
                long frameCount = 0;
                if ((xingFlags & 0x01) != 0 && p + 4 <= data.Length)
                {
                    frameCount = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(p, 4));
                    p += 4;
                }
                if (frameCount > 0)
                {
                    duration = frameCount * (double)samplesPerFrame / sampleRate;
                    isVbr = tag == "Xing";
                }
            }
        }

        if (duration <= 0)
        {
            var audioEnd = data.Length;
            if (audioEnd - frameStart >= 128
                && data[audioEnd - 128] == (byte)'T' && data[audioEnd - 127] == (byte)'A' && data[audioEnd - 126] == (byte)'G')
            {
                audioEnd -= 128; // 跳过 ID3v1 标签
            }
            var audioBytes = audioEnd - frameStart;
            if (audioBytes > 0 && bitrateKbps > 0)
            {
                duration = audioBytes * 8d / (bitrateKbps * 1000d);
            }
        }

        info = new Mp3AudioInfo(
            mpegVersion,
            3,
            bitrateKbps,
            sampleRate,
            channelsCount,
            duration,
            isVbr,
            hasId3v2,
            title,
            artist,
            album);
        return true;
    }

    public static string Describe(byte[] mp3Bytes)
    {
        return TryParse(mp3Bytes, out var info) && info is not null
            ? info.Summary
            : "unknown MP3";
    }

    private static int GetBitrate(int versionBits, int bitrateIndex)
    {
        // MPEG-1 使用 32-320 kbps 表，MPEG-2/2.5 (LSF) 使用 8-160 kbps 表
        var table = versionBits == 3 ? BitrateTableMpeg1 : BitrateTableMpeg2;
        return bitrateIndex >= 0 && bitrateIndex < table.Length ? table[bitrateIndex] : 0;
    }

    private static int GetSampleRate(int versionBits, int sampleRateIndex)
    {
        if (sampleRateIndex < 0 || sampleRateIndex >= 3) return 0;
        return versionBits switch
        {
            3 => SampleRateMpeg1[sampleRateIndex],
            2 => SampleRateMpeg2[sampleRateIndex],
            _ => SampleRateMpeg25[sampleRateIndex]
        };
    }

    private static int GetFrameLength(int versionBits, int bitrateKbps, int sampleRate, int padding)
    {
        // Layer III 帧长：MPEG-1 = 144 * bitrate / samplerate + padding；MPEG-2/2.5 = 72 * ... + padding
        var coefficient = versionBits == 3 ? 144 : 72;
        return coefficient * bitrateKbps * 1000 / sampleRate + padding;
    }

    private static int ReadSyncSafe(ReadOnlySpan<byte> bytes)
    {
        return ((bytes[0] & 0x7F) << 21)
             | ((bytes[1] & 0x7F) << 14)
             | ((bytes[2] & 0x7F) << 7)
             | (bytes[3] & 0x7F);
    }

    private static void ParseId3v2Frames(
        ReadOnlySpan<byte> data,
        int majorVersion,
        int limit,
        ref string title,
        ref string artist,
        ref string album)
    {
        var pos = 10;
        while (pos < limit)
        {
            string frameId;
            int frameSize;
            int headerSize;
            if (majorVersion == 2)
            {
                if (pos + 6 > limit) break;
                frameId = Encoding.ASCII.GetString(data.Slice(pos, 3));
                frameSize = (data[pos + 3] << 16) | (data[pos + 4] << 8) | data[pos + 5];
                headerSize = 6;
            }
            else
            {
                if (pos + 10 > limit) break;
                frameId = Encoding.ASCII.GetString(data.Slice(pos, 4));
                var sizeBytes = data.Slice(pos + 4, 4);
                frameSize = majorVersion == 4
                    ? ReadSyncSafe(sizeBytes)
                    : BinaryPrimitives.ReadInt32BigEndian(sizeBytes);
                headerSize = 10;
            }

            if (frameSize <= 0 || !IsFrameId(frameId)) break;
            var payloadStart = pos + headerSize;
            if (payloadStart + frameSize > limit) break;

            string? target = frameId switch
            {
                "TIT2" or "TT2" => "title",
                "TPE1" or "TP1" => "artist",
                "TALB" or "TAL" => "album",
                _ => null
            };
            if (target is not null)
            {
                var text = DecodeTextFrame(data.Slice(payloadStart, frameSize));
                if (target == "title" && title.Length == 0) title = text;
                else if (target == "artist" && artist.Length == 0) artist = text;
                else if (target == "album" && album.Length == 0) album = text;
            }
            pos = payloadStart + frameSize;
        }
    }

    private static bool IsFrameId(string id)
    {
        if (id.Length == 0) return false;
        foreach (var c in id)
        {
            if (!(c is >= 'A' and <= 'Z' || c is >= '0' and <= '9')) return false;
        }
        return true;
    }

    private static string DecodeTextFrame(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1) return string.Empty;
        var encoding = payload[0];
        var body = payload[1..];
        string text;
        try
        {
            text = encoding switch
            {
                0 => Encoding.Latin1.GetString(body),
                1 => DecodeUtf16WithBom(body),
                2 => Encoding.BigEndianUnicode.GetString(body),
                3 => Encoding.UTF8.GetString(body),
                _ => Encoding.Latin1.GetString(body)
            };
        }
        catch
        {
            return string.Empty;
        }
        var nul = text.IndexOf('\0');
        if (nul >= 0) text = text[..nul];
        return text.Trim();
    }

    private static string DecodeUtf16WithBom(ReadOnlySpan<byte> body)
    {
        if (body.Length >= 2 && body[0] == 0xFF && body[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(body[2..]);
        }
        if (body.Length >= 2 && body[0] == 0xFE && body[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(body[2..]);
        }
        return Encoding.Unicode.GetString(body);
    }
}
