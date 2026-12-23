using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TSC.Rendering;

/// <summary>
/// Implements the TAPSONIC TOP Country=Default music-resource transform used by ReSONANCE LAN tests.
/// This is compatibility wrapping, not encryption. The input Ogg Opus stream is never transcoded.
/// </summary>
internal static class LanGameResourceOpus
{
    private const int MaxInputBytes = 100 * 1024 * 1024;
    private const string KeyName = "Enc_Def_4f20a832e8312a8bbacc42d7498a14fa";
    private static readonly uint[] OggCrcTable = BuildOggCrcTable();

    public static byte[] Encode(ReadOnlySpan<byte> oggBytes)
    {
        ValidateOggOpus(oggBytes);
        return Transform(oggBytes);
    }

    public static void ValidateGameResource(ReadOnlySpan<byte> resourceBytes)
    {
        if (resourceBytes.Length is < 47 or > MaxInputBytes)
            throw new InvalidDataException("Game resource size must be between 47 bytes and 100 MiB.");
        ValidateOggOpus(Transform(resourceBytes));
    }

    public static byte[] DecodeGameResource(ReadOnlySpan<byte> resourceBytes)
    {
        if (resourceBytes.Length is < 47 or > MaxInputBytes)
            throw new InvalidDataException("Game resource size must be between 47 bytes and 100 MiB.");
        var decoded = Transform(resourceBytes);
        ValidateOggOpus(decoded);
        return decoded;
    }

    public static void ValidateOggOpusData(ReadOnlySpan<byte> oggBytes)
        => ValidateOggOpus(oggBytes);

    private static byte[] Transform(ReadOnlySpan<byte> data)
    {
        var output = new byte[data.Length];
        var stream = new MusicStream();
        Span<byte> keyBytes = stackalloc byte[sizeof(ulong)];
        ulong word = 0;
        var keyIndex = keyBytes.Length;
        for (var i = 0; i < data.Length; i++)
        {
            if (keyIndex == keyBytes.Length)
            {
                word = stream.NextWord();
                BinaryPrimitives.WriteUInt64LittleEndian(keyBytes, word);
                keyIndex = 0;
            }
            output[i] = (byte)(data[i] ^ keyBytes[keyIndex++]);
        }
        return output;
    }

    private static void ValidateOggOpus(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 47 or > MaxInputBytes)
            throw new InvalidDataException("Input must be a standard Ogg Opus file between 47 bytes and 100 MiB.");

        var headerEnd = 27 + data[26];
        if (!data[..5].SequenceEqual("OggS\0"u8) || data[26] == 0 ||
            headerEnd + 8 > data.Length || !data.Slice(headerEnd, 8).SequenceEqual("OpusHead"u8))
        {
            throw new InvalidDataException("Expected standard Ogg Opus, not game-wrapped audio or another format.");
        }

        var cursor = 0;
        uint expectedSequence = 0;
        uint? serial = null;
        var ended = false;
        while (cursor < data.Length)
        {
            if (ended || cursor + 27 > data.Length || !data.Slice(cursor, 5).SequenceEqual("OggS\0"u8))
                throw new InvalidDataException($"Invalid/truncated Ogg header or trailing data at byte {cursor}.");

            var flags = data[cursor + 5];
            var segmentCount = data[cursor + 26];
            var payloadStart = cursor + 27 + segmentCount;
            if (payloadStart > data.Length)
                throw new InvalidDataException($"Truncated Ogg lacing table at byte {cursor}.");

            var bodyLength = 0;
            for (var i = cursor + 27; i < payloadStart; i++)
                bodyLength += data[i];
            var end = payloadStart + bodyLength;
            if (end > data.Length)
                throw new InvalidDataException($"Truncated Ogg page body at byte {cursor}.");

            var pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(cursor + 14, 4));
            var pageSequence = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(cursor + 18, 4));
            var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(cursor + 22, 4));
            if ((flags & 0xF8) != 0 || pageSequence != expectedSequence || (serial.HasValue && serial.Value != pageSerial))
                throw new InvalidDataException("Chained, multiplexed or out-of-order Ogg streams are unsupported.");
            if ((expectedSequence == 0 && (flags & 2) == 0) || (expectedSequence != 0 && (flags & 2) != 0))
                throw new InvalidDataException("Invalid Ogg beginning-of-stream flag.");
            serial = pageSerial;

            uint crc = 0;
            for (var i = cursor; i < end; i++)
            {
                var value = i >= cursor + 22 && i < cursor + 26 ? (byte)0 : data[i];
                var tableIndex = (int)(((crc >> 24) ^ value) & 0xFF);
                crc = (crc << 8) ^ OggCrcTable[tableIndex];
            }
            if (crc != expectedCrc)
                throw new InvalidDataException($"Ogg checksum mismatch on page {expectedSequence}.");

            expectedSequence++;
            cursor = end;
            ended = (flags & 4) != 0;
        }

        if (!ended)
            throw new InvalidDataException("Ogg stream is missing its final end-of-stream page.");
    }

    private static uint[] BuildOggCrcTable()
    {
        var table = new uint[256];
        for (var index = 0; index < table.Length; index++)
        {
            var value = (uint)index << 24;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 0x80000000) != 0 ? (value << 1) ^ 0x04C11DB7u : value << 1;
            table[index] = value;
        }
        return table;
    }

    private sealed class MusicStream
    {
        private ulong _first;
        private ulong _second;

        public MusicStream()
        {
            var seed = MD5.HashData(Encoding.ASCII.GetBytes("sea_salt_" + KeyName + ":-)"));
            _first = BinaryPrimitives.ReadUInt64LittleEndian(seed.AsSpan(0, 8));
            _second = BinaryPrimitives.ReadUInt64LittleEndian(seed.AsSpan(8, 8));
            ulong first = 0;
            ulong second = 0;
            foreach (var word in new[] { 0xBEAC0467EBA5FACBul, 0xD86B048B86AA9922ul })
            {
                for (var bit = 0; bit < 64; bit++)
                {
                    if ((word & (1ul << bit)) != 0)
                    {
                        first ^= _first;
                        second ^= _second;
                    }
                    _ = NextWord();
                }
            }
            _first = first;
            _second = second;
            for (var i = 0; i < 16; i++)
                _ = NextWord();
        }

        public ulong NextWord()
        {
            var first = _first;
            var second = _second;
            var result = unchecked(first + second);
            second ^= first;
            _first = unchecked(((first >> 9) ^ second ^ (second << 14)) | (first << 55));
            _second = (second << 36) | (second >> 28);
            return result;
        }
    }
}


internal sealed record LanEditorTestMetadataPayload(
    string Title,
    string Artist,
    double Bpm,
    byte[] Cover,
    string? ScPasscode,
    byte[]? Preview);

internal static class LanEditorTestMetadataPacket
{
    public const int MaxImageBytes = 2 * 1024 * 1024;
    public const int MaxPreviewBytes = 8 * 1024 * 1024;
    private const int MaxTextBytes = 1024;
    private const int HeaderV1Bytes = 32;
    private const int HeaderV2Bytes = 40;
    private const int MaxPacketBytes = HeaderV2Bytes + MaxTextBytes * 2 + MaxImageBytes + MaxPreviewBytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] Encode(int songId, string title, string artist, double bpm, ReadOnlySpan<byte> image)
    {
        ValidateCommon(songId, title, artist, bpm, image, out var titleBytes, out var artistBytes);
        var packet = new byte[checked(HeaderV1Bytes + titleBytes.Length + artistBytes.Length + image.Length)];
        "TSTMETA1"u8.CopyTo(packet);
        WriteCommonHeader(packet, songId, bpm, titleBytes.Length, artistBytes.Length, image.Length);
        var offset = HeaderV1Bytes;
        titleBytes.CopyTo(packet, offset);
        offset += titleBytes.Length;
        artistBytes.CopyTo(packet, offset);
        offset += artistBytes.Length;
        image.CopyTo(packet.AsSpan(offset));
        return packet;
    }

    /// <summary>Encodes the complete live metadata v2 packet used by the TST LAN test helper.</summary>
    public static byte[] EncodeV2(
        int songId,
        string title,
        string artist,
        double bpm,
        ReadOnlySpan<byte> image,
        string? scPasscode,
        ReadOnlySpan<byte> preview)
    {
        ValidateCommon(songId, title, artist, bpm, image, out var titleBytes, out var artistBytes);
        var passcodeBytes = EncodeScPasscode(scPasscode);
        ValidatePreview(preview);

        var packet = new byte[checked(HeaderV2Bytes + titleBytes.Length + artistBytes.Length + image.Length + passcodeBytes.Length + preview.Length)];
        "TSTMETA2"u8.CopyTo(packet);
        WriteCommonHeader(packet, songId, bpm, titleBytes.Length, artistBytes.Length, image.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(32, 4), (uint)preview.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(36, 4), (uint)passcodeBytes.Length);

        var offset = HeaderV2Bytes;
        titleBytes.CopyTo(packet, offset);
        offset += titleBytes.Length;
        artistBytes.CopyTo(packet, offset);
        offset += artistBytes.Length;
        image.CopyTo(packet.AsSpan(offset));
        offset += image.Length;
        passcodeBytes.CopyTo(packet, offset);
        offset += passcodeBytes.Length;
        preview.CopyTo(packet.AsSpan(offset));
        return packet;
    }

    public static void Validate(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderV1Bytes || packet.Length > MaxPacketBytes)
            throw new InvalidDataException("Invalid live metadata packet size.");

        var version2 = packet[..8].SequenceEqual("TSTMETA2"u8);
        if (!version2 && !packet[..8].SequenceEqual("TSTMETA1"u8))
            throw new InvalidDataException("Invalid live metadata packet header.");

        var headerBytes = version2 ? HeaderV2Bytes : HeaderV1Bytes;
        if (packet.Length < headerBytes)
            throw new InvalidDataException("Truncated live metadata packet header.");

        var songId = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(8, 4));
        var bpm = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(packet.Slice(12, 8)));
        var titleLength = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(20, 4));
        var artistLength = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(24, 4));
        var imageLength = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(28, 4));
        var previewLength = version2 ? BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(32, 4)) : 0u;
        var passcodeLength = version2 ? BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(36, 4)) : 0u;
        var expectedLength = (ulong)headerBytes + titleLength + artistLength + imageLength + passcodeLength + previewLength;

        if (songId is not (9999991u or 9999992u or 9999993u) ||
            !double.IsFinite(bpm) || bpm <= 0 || bpm > 1_000_000 ||
            titleLength is 0 or > MaxTextBytes || artistLength is 0 or > MaxTextBytes ||
            imageLength is 0 or > MaxImageBytes ||
            version2 && (previewLength is 0 or > MaxPreviewBytes || passcodeLength is not (0 or 8)) ||
            expectedLength != (ulong)packet.Length)
            throw new InvalidDataException("Invalid live metadata packet fields.");

        var titleStart = headerBytes;
        var artistStart = checked(titleStart + (int)titleLength);
        var imageStart = checked(artistStart + (int)artistLength);
        ValidateText(packet.Slice(titleStart, (int)titleLength), "title");
        ValidateText(packet.Slice(artistStart, (int)artistLength), "artist");
        ValidateImage(packet.Slice(imageStart, (int)imageLength));

        if (version2)
        {
            var passcodeStart = checked(imageStart + (int)imageLength);
            var previewStart = checked(passcodeStart + (int)passcodeLength);
            ValidateScPasscode(packet.Slice(passcodeStart, (int)passcodeLength));
            ValidatePreview(packet.Slice(previewStart, (int)previewLength));
        }
    }

    /// <summary>
    /// Binds the requested Local Test slot and returns the requested wire version.
    /// A v2 packet can be downgraded to v1 for older clients; v1 cannot be upgraded
    /// because it contains neither preview audio nor an SC passcode.
    /// </summary>
    public static byte[] BindSongId(ReadOnlySpan<byte> packet, int songId, int requestedVersion)
    {
        if (songId is not (9999991 or 9999992 or 9999993))
            throw new InvalidDataException("Unknown Local Test song ID.");
        if (requestedVersion is not (1 or 2))
            throw new InvalidDataException("Unsupported live metadata protocol version.");
        Validate(packet);

        var sourceV2 = packet[..8].SequenceEqual("TSTMETA2"u8);
        if (requestedVersion == 2 && !sourceV2)
            throw new InvalidDataException("Complete metadata v2 is unavailable; preview audio is required.");

        if (requestedVersion == 2 || !sourceV2)
        {
            var result = packet.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), (uint)songId);
            return result;
        }

        // Convert TSTMETA2 to the legacy TSTMETA1 shape without changing the
        // source snapshot. Legacy clients simply do not receive preview/SC data.
        var bpm = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(packet.Slice(12, 8)));
        var titleLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(20, 4)));
        var artistLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(24, 4)));
        var imageLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(28, 4)));
        var titleStart = HeaderV2Bytes;
        var artistStart = titleStart + titleLength;
        var imageStart = artistStart + artistLength;
        var title = StrictUtf8.GetString(packet.Slice(titleStart, titleLength));
        var artist = StrictUtf8.GetString(packet.Slice(artistStart, artistLength));
        return Encode(songId, title, artist, bpm, packet.Slice(imageStart, imageLength));
    }

    public static LanEditorTestMetadataPayload Decode(ReadOnlySpan<byte> packet)
    {
        Validate(packet);
        var version2 = packet[..8].SequenceEqual("TSTMETA2"u8);
        var headerBytes = version2 ? HeaderV2Bytes : HeaderV1Bytes;
        var bpm = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(packet.Slice(12, 8)));
        var titleLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(20, 4)));
        var artistLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(24, 4)));
        var imageLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(28, 4)));
        var previewLength = version2 ? checked((int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(32, 4))) : 0;
        var passcodeLength = version2 ? checked((int)BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(36, 4))) : 0;
        var titleStart = headerBytes;
        var artistStart = checked(titleStart + titleLength);
        var imageStart = checked(artistStart + artistLength);
        var passcodeStart = checked(imageStart + imageLength);
        var previewStart = checked(passcodeStart + passcodeLength);
        var title = StrictUtf8.GetString(packet.Slice(titleStart, titleLength));
        var artist = StrictUtf8.GetString(packet.Slice(artistStart, artistLength));
        var cover = packet.Slice(imageStart, imageLength).ToArray();
        var passcode = passcodeLength > 0 ? Encoding.ASCII.GetString(packet.Slice(passcodeStart, passcodeLength)) : null;
        var preview = version2 ? packet.Slice(previewStart, previewLength).ToArray() : null;
        return new LanEditorTestMetadataPayload(title, artist, bpm, cover, passcode, preview);
    }

    private static void ValidateCommon(
        int songId, string title, string artist, double bpm, ReadOnlySpan<byte> image,
        out byte[] titleBytes, out byte[] artistBytes)
    {
        if (songId is not (9999991 or 9999992 or 9999993))
            throw new InvalidDataException("Unknown Local Test song ID.");
        titleBytes = EncodeText(title, "title");
        artistBytes = EncodeText(artist, "artist");
        if (!double.IsFinite(bpm) || bpm <= 0 || bpm > 1_000_000)
            throw new InvalidDataException("Metadata BPM must be a positive finite number.");
        ValidateImage(image);
    }

    private static void WriteCommonHeader(Span<byte> packet, int songId, double bpm, int titleLength, int artistLength, int imageLength)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(8, 4), (uint)songId);
        BinaryPrimitives.WriteInt64LittleEndian(packet.Slice(12, 8), BitConverter.DoubleToInt64Bits(bpm));
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(20, 4), (uint)titleLength);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(24, 4), (uint)artistLength);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.Slice(28, 4), (uint)imageLength);
    }

    private static byte[] EncodeText(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(character => character < 0x20 || character == 0x7f))
            throw new InvalidDataException($"Metadata {name} must be nonempty and contain no control characters.");
        try
        {
            var bytes = StrictUtf8.GetBytes(value);
            if (bytes.Length > MaxTextBytes)
                throw new InvalidDataException($"Metadata {name} exceeds 1024 UTF-8 bytes.");
            return bytes;
        }
        catch (EncoderFallbackException ex)
        {
            throw new InvalidDataException($"Metadata {name} is not valid UTF-8 text.", ex);
        }
    }

    private static byte[] EncodeScPasscode(string? value)
    {
        value ??= string.Empty;
        if (value.Length == 0)
            return [];
        if (value.Length != 8 || value.Any(character => character is < '1' or > '4'))
            throw new InvalidDataException("SC passcode must be empty or exactly 8 digits using only 1, 2, 3 and 4.");
        return Encoding.ASCII.GetBytes(value);
    }

    private static void ValidateScPasscode(ReadOnlySpan<byte> passcode)
    {
        if (passcode.Length is not (0 or 8))
            throw new InvalidDataException("SC passcode must be empty or exactly 8 digits.");
        foreach (var digit in passcode)
            if (digit < (byte)'1' || digit > (byte)'4')
                throw new InvalidDataException("SC passcode must contain only digits 1, 2, 3 and 4.");
    }

    private static void ValidatePreview(ReadOnlySpan<byte> preview)
    {
        if (preview.Length is < 1 or > MaxPreviewBytes ||
            !preview[..Math.Min(preview.Length, 4)].SequenceEqual("OggS"u8) ||
            preview[..Math.Min(preview.Length, 512)].IndexOf("OpusHead"u8) < 0)
            throw new InvalidDataException("Preview must be plain Ogg Opus, up to 8 MiB.");
    }

    private static void ValidateText(ReadOnlySpan<byte> bytes, string name)
    {
        string value;
        try { value = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"Metadata {name} is not valid UTF-8 text.", ex);
        }
        if (string.IsNullOrWhiteSpace(value) || value.Any(character => character < 0x20 || character == 0x7f))
            throw new InvalidDataException($"Metadata {name} must be nonempty and contain no control characters.");
    }

    private static void ValidateImage(ReadOnlySpan<byte> image)
    {
        if (image.Length is < 1 or > MaxImageBytes)
            throw new InvalidDataException("Metadata cover must be between 1 byte and 2 MiB.");

        int width;
        int height;
        if (image.Length >= 24 && image[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }) &&
            image.Slice(12, 4).SequenceEqual("IHDR"u8))
        {
            var pngWidth = BinaryPrimitives.ReadUInt32BigEndian(image.Slice(16, 4));
            var pngHeight = BinaryPrimitives.ReadUInt32BigEndian(image.Slice(20, 4));
            if (pngWidth is 0 or > 2048 || pngHeight is 0 or > 2048)
                throw new InvalidDataException("Metadata cover dimensions must not exceed 2048 × 2048.");
            width = (int)pngWidth;
            height = (int)pngHeight;
        }
        else if (image.Length >= 4 && image[0] == 0xff && image[1] == 0xd8)
        {
            (width, height) = ReadJpegDimensions(image);
        }
        else if (image.Length >= 30 && image[..4].SequenceEqual("RIFF"u8) && image.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            (width, height) = ReadWebpDimensions(image);
        }
        else
        {
            throw new InvalidDataException("Metadata cover must be PNG, JPEG or WebP.");
        }

        if (width is < 1 or > 2048 || height is < 1 or > 2048)
            throw new InvalidDataException("Metadata cover dimensions must not exceed 2048 × 2048.");
    }

    private static (int Width, int Height) ReadJpegDimensions(ReadOnlySpan<byte> image)
    {
        var position = 2;
        while (position + 4 <= image.Length)
        {
            if (image[position] != 0xff)
                throw new InvalidDataException("Invalid JPEG marker sequence in metadata cover.");
            while (position < image.Length && image[position] == 0xff)
                position++;
            if (position >= image.Length)
                break;
            var marker = image[position++];
            if (marker is 0xd8 or 0xd9 or 0x01 or >= 0xd0 and <= 0xd7)
                continue;
            if (position + 2 > image.Length)
                break;
            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(image.Slice(position, 2));
            if (segmentLength < 2 || position + segmentLength > image.Length)
                throw new InvalidDataException("Truncated JPEG metadata cover.");
            if (marker is 0xc0 or 0xc1 or 0xc2 or 0xc3 or 0xc5 or 0xc6 or 0xc7 or 0xc9 or 0xca or 0xcb or 0xcd or 0xce or 0xcf)
            {
                if (segmentLength < 7)
                    throw new InvalidDataException("Invalid JPEG frame header in metadata cover.");
                var height = BinaryPrimitives.ReadUInt16BigEndian(image.Slice(position + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(image.Slice(position + 5, 2));
                return (width, height);
            }
            if (marker == 0xda)
                break;
            position += segmentLength;
        }
        throw new InvalidDataException("Could not read JPEG dimensions from metadata cover.");
    }

    private static (int Width, int Height) ReadWebpDimensions(ReadOnlySpan<byte> image)
    {
        var chunk = image.Slice(12, 4);
        if (chunk.SequenceEqual("VP8X"u8) && image.Length >= 30)
        {
            var width = 1 + ReadUInt24LittleEndian(image.Slice(24, 3));
            var height = 1 + ReadUInt24LittleEndian(image.Slice(27, 3));
            return (width, height);
        }
        if (chunk.SequenceEqual("VP8L"u8) && image.Length >= 25 && image[20] == 0x2f)
        {
            var b1 = image[21];
            var b2 = image[22];
            var b3 = image[23];
            var b4 = image[24];
            var width = 1 + b1 + ((b2 & 0x3f) << 8);
            var height = 1 + (b2 >> 6) + (b3 << 2) + ((b4 & 0x0f) << 10);
            return (width, height);
        }
        if (chunk.SequenceEqual("VP8 "u8) && image.Length >= 30 &&
            image.Slice(23, 3).SequenceEqual(new byte[] { 0x9d, 0x01, 0x2a }))
        {
            var width = BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(26, 2)) & 0x3fff;
            var height = BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(28, 2)) & 0x3fff;
            return (width, height);
        }
        throw new InvalidDataException("Could not read WebP dimensions from metadata cover.");
    }

    private static int ReadUInt24LittleEndian(ReadOnlySpan<byte> value)
        => value[0] | (value[1] << 8) | (value[2] << 16);
}

/// <summary>
/// In-process implementation of the TST-EDITOR/1 LAN test service. It replaces the Python
/// conversion/check/server subprocesses while preserving the phone-facing HTTP and UDP protocol.
/// </summary>
internal sealed class LanEditorTestService : IDisposable
{
    private const int DefaultPort = 8765;
    private const int MaxMusicBytes = 100 * 1024 * 1024;
    private const int MaxChartBytes = 8 * 1024 * 1024;
    private const int MaxTstsPackageBytes = 32 * 1024 * 1024;
    private const long MaxTstsUnpackedBytes = 128L * 1024 * 1024;
    private const int MaxTstsArchiveEntries = 128;
    private const int MaxJudgmentsBytes = 1024 * 1024;
    private const int MaxMetadataPacketBytes = 40 + 2 * 1024 + LanEditorTestMetadataPacket.MaxImageBytes + LanEditorTestMetadataPacket.MaxPreviewBytes;
    private const int MaxActiveClients = 32;
    private const int MaxActivePlays = 8;
    private const long PlayLifetimeMs = 120_000;
    private const long ReservedPlayLifetimeMs = 1_800_000;
    private const long RetiredPlayLifetimeMs = 600_000;

    private static readonly string[] Difficulties = ["easy", "normal", "hard", "expert", "sc"];
    private static readonly string[] TimingKeys = ["perfect_plus", "perfect", "good"];
    private static readonly string[] TimingHeaders =
    [
        "X-TST-Judgment-Perfect-Plus-Ms",
        "X-TST-Judgment-Perfect-Ms",
        "X-TST-Judgment-Good-Ms"
    ];
    private static readonly Regex ChartNamePattern = new(@"(?:[a-zA-Z0-9_-]+_)?(easy|normal|hard|expert|sc)\.ares\z", RegexOptions.Compiled);
    private static readonly Regex DiscoveryPattern = new(@"\ATST-EDITOR/1 DISCOVER ([0-9a-f]{32})\z", RegexOptions.Compiled);
    private static readonly Regex PlayIdPattern = new(@"\A[0-9a-f]{16}\z", RegexOptions.Compiled);
    private static readonly Regex NoncePattern = new(@"\A[0-9a-f]{32}\z", RegexOptions.Compiled);
    private static readonly Regex AvailabilityPathPattern = new(@"\A/tst-editor/v1/songs/(999999[123])/(easy|normal|hard|expert|sc)/availability\z", RegexOptions.Compiled);
    private static readonly Regex MetadataPathPattern = new(@"\A/tst-editor/v([12])/songs/(999999[123])/metadata\z", RegexOptions.Compiled);
    private static readonly Regex ResourcePathPattern = new(@"\A/tst-editor/v1/songs/(999999[123])/(easy|normal|hard|expert|sc)/(chart\.ares|music\.opus)\z", RegexOptions.Compiled);
    private static readonly Regex PackagePathPattern = new(@"\A/tst-editor/v1/songs/(999999[123])/(easy|normal|hard|expert|sc)/([0-9a-f]{64})\.tsts\z", RegexOptions.Compiled);

    private readonly object _sync = new();
    private readonly object _musicCacheSync = new();
    private readonly string _audioDirectory;
    private readonly string _chartDirectory;
    private readonly string? _packagePath;
    private readonly string? _packageMetadataPath;
    private readonly int _port;
    private readonly bool _adbOnly;
    private readonly Action<string> _log;
    private readonly Dictionary<(string Peer, string PlayId), PlaySnapshot> _snapshots = new();
    private readonly Dictionary<(string Peer, string PlayId), PackagePlaySnapshot> _packageSnapshots = new();
    private readonly Dictionary<(string Peer, string PlayId), long> _retired = new();
    private readonly Dictionary<(string Peer, string PlayId), HashSet<string>> _served = new();
    private readonly ConcurrentDictionary<int, TcpClient> _clients = new();
    private readonly ConcurrentDictionary<int, Task> _clientTasks = new();
    private readonly SemaphoreSlim _clientSlots = new(MaxActiveClients, MaxActiveClients);
    private int _nextClientId;
    private PreparedPackage? _current;
    private PreparedTstsPackage? _currentTsts;
    private byte[]? _cachedMusicDigest;
    private byte[]? _cachedMusic;
    private string _message = "Preparing LAN test exports";
    private TcpListener? _tcpListener;
    private UdpClient? _udpServer;
    private CancellationTokenSource? _shutdown;
    private Task? _acceptTask;
    private Task? _udpTask;
    private Task? _monitorTask;

    public LanEditorTestService(
        string audioDirectory, string chartDirectory, int port, bool adbOnly, Action<string> log,
        string? packagePath = null)
    {
        _audioDirectory = Path.GetFullPath(audioDirectory);
        _chartDirectory = Path.GetFullPath(chartDirectory);
        _packagePath = string.IsNullOrWhiteSpace(packagePath) ? null : Path.GetFullPath(packagePath);
        _packageMetadataPath = _packagePath is null ? null : Path.Combine(Path.GetDirectoryName(_packagePath)!, "metadata.bin");
        _port = port > 0 ? port : DefaultPort;
        _adbOnly = adbOnly;
        _log = log ?? (_ => { });
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_shutdown is not null)
                throw new InvalidOperationException("The LAN editor service is already running.");
        }

        RefreshDataNow();
        var shutdown = new CancellationTokenSource();
        TcpListener? tcp = null;
        UdpClient? udp = null;
        try
        {
            var listenAddress = _adbOnly ? IPAddress.Loopback : IPAddress.Any;
            var startedTcp = new TcpListener(listenAddress, _port);
            tcp = startedTcp;
            startedTcp.Server.ExclusiveAddressUse = true;
            startedTcp.Start(64);

            if (!_adbOnly)
            {
                var startedUdp = new UdpClient(AddressFamily.InterNetwork);
                udp = startedUdp;
                startedUdp.Client.ExclusiveAddressUse = true;
                startedUdp.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
            }

            lock (_sync)
            {
                if (_shutdown is not null)
                    throw new InvalidOperationException("The Local Test service is already running.");
                _shutdown = shutdown;
                _tcpListener = startedTcp;
                _udpServer = udp;
                _acceptTask = Task.Run(() => AcceptLoopAsync(startedTcp, shutdown.Token));
                var startedUdp = udp;
                _udpTask = startedUdp is null ? null : Task.Run(() => DiscoveryLoopAsync(startedUdp, shutdown.Token));
                _monitorTask = Task.Run(() => MonitorLoopAsync(shutdown.Token));
            }

            _log(_packagePath is null
                ? "Transfer mode: LEGACY (separate chart.ares + music.opus)"
                : "Transfer mode: complete .tsts package (exact difficulty only)");
            _log(_adbOnly
                ? $"Editor service listening on loopback TCP {_port} (ADB only; LAN disabled)"
                : $"Editor service listening on TCP {_port} + LAN discovery");
        }
        catch
        {
            shutdown.Cancel();
            try { tcp?.Stop(); } catch { }
            try { udp?.Dispose(); } catch { }
            lock (_sync)
            {
                _shutdown = null;
                _tcpListener = null;
                _udpServer = null;
                _acceptTask = null;
                _udpTask = null;
                _monitorTask = null;
            }
            shutdown.Dispose();
            throw;
        }
    }

    public void RefreshDataNow()
    {
        if (!RefreshDataCore(out var message))
            throw new InvalidOperationException(message.StartsWith("Not ready: ", StringComparison.Ordinal)
                ? message[11..]
                : message);
    }

    public void Stop()
    {
        CancellationTokenSource? shutdown;
        TcpListener? tcp;
        UdpClient? udp;
        Task? acceptTask;
        Task? udpTask;
        Task? monitorTask;
        lock (_sync)
        {
            shutdown = _shutdown;
            tcp = _tcpListener;
            udp = _udpServer;
            acceptTask = _acceptTask;
            udpTask = _udpTask;
            monitorTask = _monitorTask;
            _shutdown = null;
            _tcpListener = null;
            _udpServer = null;
            _acceptTask = null;
            _udpTask = null;
            _monitorTask = null;
        }

        if (shutdown is null)
            return;

        try { shutdown.Cancel(); } catch { }
        try { tcp?.Stop(); } catch { }
        try { udp?.Dispose(); } catch { }
        foreach (var client in _clients.Values)
        {
            try { client.Dispose(); } catch { }
        }

        var tasks = new List<Task>();
        if (acceptTask is not null) tasks.Add(acceptTask);
        if (udpTask is not null) tasks.Add(udpTask);
        if (monitorTask is not null) tasks.Add(monitorTask);
        tasks.AddRange(_clientTasks.Values);
        try { Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        shutdown.Dispose();
        _log("LAN editor service stopped");
    }

    public void Dispose()
    {
        Stop();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                if (!_clientSlots.Wait(0))
                {
                    client.Dispose();
                    continue;
                }

                var id = Interlocked.Increment(ref _nextClientId);
                _clients[id] = client;
                var task = Task.Run(() => HandleClient(client), CancellationToken.None);
                _clientTasks[id] = task;
                _ = task.ContinueWith(completedTask =>
                {
                    _clientTasks.TryRemove(id, out _);
                    _clients.TryRemove(id, out _);
                    _clientSlots.Release();
                    try { client.Dispose(); } catch { }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
            _log("LAN editor listener stopped unexpectedly: " + ex.Message);
        }
    }

    private async Task DiscoveryLoopAsync(UdpClient server, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await server.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                if (received.Buffer.Length > 128 || !IsPrivateAddress(received.RemoteEndPoint.Address))
                    continue;
                var request = Encoding.ASCII.GetString(received.Buffer);
                var match = DiscoveryPattern.Match(request);
                if (!match.Success)
                    continue;
                var reply = Encoding.ASCII.GetBytes("TST-EDITOR/1 OFFER " + match.Groups[1].Value);
                try { await server.SendAsync(reply.AsMemory(), received.RemoteEndPoint, cancellationToken).ConfigureAwait(false); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException)
        {
            _log("LAN discovery stopped unexpectedly: " + ex.Message);
        }
    }

    private async Task MonitorLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                _ = RefreshDataCore(out _);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private bool RefreshDataCore(out string message)
    {
        if (_packagePath is not null)
            return RefreshTstsPackageCore(out message);

        try
        {
            var selected = SelectFiles();
            var identity = GetIdentity(selected);
            lock (_sync)
            {
                Prune(Environment.TickCount64);
                if (_current is not null && string.Equals(_current.Identity, identity, StringComparison.Ordinal))
                {
                    message = _message;
                    return true;
                }
                _current = null;
            }

            var prepared = LoadPackage(selected, identity);
            message = $"Ready: {Path.GetFileName(prepared.MusicPath)}; charts: {string.Join(", ", prepared.Charts.Keys)}";
            bool changed;
            lock (_sync)
            {
                _current = prepared;
                changed = !string.Equals(message, _message, StringComparison.Ordinal);
                _message = message;
            }
            if (changed)
                _log(message);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException or SocketException)
        {
            message = "Not ready: " + ex.Message;
            bool changed;
            lock (_sync)
            {
                _current = null;
                changed = !string.Equals(message, _message, StringComparison.Ordinal);
                _message = message;
            }
            if (changed)
                _log(message);
            return false;
        }
    }

    private bool RefreshTstsPackageCore(out string message)
    {
        try
        {
            var packagePath = _packagePath!;
            var directory = Path.GetDirectoryName(packagePath)!;
            if (File.Exists(Path.Combine(directory, ".lan-test-writing")))
                throw new InvalidOperationException("LAN test data is being refreshed; retry shortly.");

            var identity = GetTstsPackageIdentity(packagePath);
            lock (_sync)
            {
                Prune(Environment.TickCount64);
                if (_currentTsts is not null && string.Equals(_currentTsts.Identity, identity, StringComparison.Ordinal))
                {
                    message = _message;
                    return true;
                }
                _currentTsts = null;
            }

            var prepared = LoadTstsPackage(packagePath, identity);
            message = $"Ready: {Path.GetFileName(packagePath)}; charts: {string.Join(", ", Difficulties.Where(prepared.Charts.Contains))}";
            bool changed;
            lock (_sync)
            {
                _currentTsts = prepared;
                changed = !string.Equals(message, _message, StringComparison.Ordinal);
                _message = message;
            }
            if (changed)
                _log(message);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException or SocketException)
        {
            message = "Not ready: " + ex.Message;
            bool changed;
            lock (_sync)
            {
                _currentTsts = null;
                changed = !string.Equals(message, _message, StringComparison.Ordinal);
                _message = message;
            }
            if (changed)
                _log(message);
            return false;
        }
    }

    private string GetTstsPackageIdentity(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is <= 0 or > MaxTstsPackageBytes)
            throw new InvalidDataException($"The .tsts package must be between 1 byte and {MaxTstsPackageBytes / (1024 * 1024)} MiB.");
        var identity = Path.GetFullPath(path) + "\0" + info.Length.ToString(CultureInfo.InvariantCulture) + "\0" +
                       info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "\0" +
                       info.CreationTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        if (_packageMetadataPath is null)
            return identity;
        var metadata = new FileInfo(_packageMetadataPath);
        return metadata.Exists
            ? identity + "\0metadata\0" + metadata.Length.ToString(CultureInfo.InvariantCulture) + "\0" +
              metadata.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "\0" +
              metadata.CreationTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
            : identity + "\0metadata-missing";
    }

    private PreparedTstsPackage LoadTstsPackage(string path, string beforeIdentity)
    {
        var packageBytes = File.ReadAllBytes(path);
        if (packageBytes.Length is <= 0 or > MaxTstsPackageBytes)
            throw new InvalidDataException("The .tsts package exceeds the 32 MiB client limit.");
        if (!string.Equals(GetTstsPackageIdentity(path), beforeIdentity, StringComparison.Ordinal))
            throw new InvalidDataException("Package changed while reading; wait for the export to finish.");

        var charts = new HashSet<string>(StringComparer.Ordinal);
        var judgments = new Dictionary<string, JudgmentWindow>(StringComparer.Ordinal);
        double? bpm = null;
        using (var memory = new MemoryStream(packageBytes, writable: false))
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Read, leaveOpen: false))
        {
            if (archive.Entries.Count > MaxTstsArchiveEntries || archive.Entries.Sum(entry => entry.Length) > MaxTstsUnpackedBytes)
                throw new InvalidDataException("The .tsts archive exceeds 128 entries or 128 MiB uncompressed.");

            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName;
                var normalized = name.TrimEnd('/');
                if (string.IsNullOrWhiteSpace(name) || name.Contains('\\') || name.Contains(':') ||
                    name.StartsWith("/", StringComparison.Ordinal) ||
                    normalized.Split('/').Any(part => part is "" or "." or "..") ||
                    ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    throw new InvalidDataException("The .tsts archive contains an unsafe entry: " + name);
                if (!entries.TryAdd(normalized, entry))
                    throw new InvalidDataException("The .tsts archive contains a duplicate entry: " + normalized);
            }

            if (!entries.TryGetValue("song.json", out var songJsonEntry))
                throw new InvalidDataException("The .tsts package is missing root song.json.");
            if (!entries.TryGetValue("song.opus", out var musicEntry))
                throw new InvalidDataException("The .tsts package is missing song.opus.");
            var songJsonBytes = ReadTstsEntry(songJsonEntry, 1024 * 1024);
            using (var document = JsonDocument.Parse(songJsonBytes))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("song.json must contain an object.");
                if (document.RootElement.TryGetProperty("bpm", out var bpmElement) &&
                    bpmElement.ValueKind == JsonValueKind.Number && bpmElement.TryGetDouble(out var parsedBpm) &&
                    double.IsFinite(parsedBpm) && parsedBpm is > 0 and <= 10000)
                    bpm = parsedBpm;

                if (document.RootElement.TryGetProperty("judgment_windows_ms", out var profilesElement))
                {
                    if (profilesElement.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("judgment_windows_ms must be an object.");
                    foreach (var difficultyProperty in profilesElement.EnumerateObject())
                    {
                        var difficulty = difficultyProperty.Name;
                        if (!Difficulties.Contains(difficulty, StringComparer.Ordinal))
                            throw new InvalidDataException("Unknown judgment difficulty: " + difficulty);
                        var profile = difficultyProperty.Value;
                        if (profile.ValueKind != JsonValueKind.Object ||
                            !profile.TryGetProperty("perfect_plus", out var plusElement) || !plusElement.TryGetInt32(out var plus) ||
                            !profile.TryGetProperty("perfect", out var perfectElement) || !perfectElement.TryGetInt32(out var perfect) ||
                            !profile.TryGetProperty("good", out var goodElement) || !goodElement.TryGetInt32(out var good))
                            throw new InvalidDataException($"{difficulty}: judgment windows must be integer perfect_plus, perfect and good values.");
                        if (plus < 1 || plus > perfect || perfect > good)
                            throw new InvalidDataException($"{difficulty}: require 1 <= Perfect+ <= Perfect <= Good.");
                        judgments[difficulty] = new JudgmentWindow(plus, perfect, good);
                    }
                }
            }

            var music = ReadTstsEntry(musicEntry, MaxMusicBytes);
            if (music.AsSpan().StartsWith("OggS"u8))
                LanGameResourceOpus.ValidateOggOpusData(music);
            else
                LanGameResourceOpus.ValidateGameResource(music);

            foreach (var difficulty in Difficulties)
            {
                if (!entries.TryGetValue($"charts/{difficulty}.ares", out var chartEntry))
                    continue;
                var chartBytes = ReadTstsEntry(chartEntry, MaxChartBytes);
                if (chartBytes.Length < 16)
                    throw new InvalidDataException($"charts/{difficulty}.ares is too short.");
                charts.Add(difficulty);
            }
            if (charts.Count == 0)
                throw new InvalidDataException("The .tsts package contains no charts/easy.ares, normal.ares, hard.ares, expert.ares or sc.ares.");
        }

        byte[]? metadataPacket = null;
        if (_packageMetadataPath is not null && File.Exists(_packageMetadataPath))
        {
            try
            {
                var candidate = ReadExport(_packageMetadataPath, MaxMetadataPacketBytes);
                LanEditorTestMetadataPacket.Validate(candidate);
                metadataPacket = candidate;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _log("Live difficulty-screen metadata unavailable: " + ex.Message);
            }
        }
        if (!string.Equals(GetTstsPackageIdentity(path), beforeIdentity, StringComparison.Ordinal))
            throw new InvalidDataException("Package changed while reading; wait for the export to finish.");
        return new PreparedTstsPackage(beforeIdentity, packageBytes, Convert.ToHexString(SHA256.HashData(packageBytes)).ToLowerInvariant(),
            charts, judgments, bpm, metadataPacket);
    }

    private static byte[] ReadTstsEntry(ZipArchiveEntry entry, int maximum)
    {
        if (entry.Length is <= 0 || entry.Length > maximum)
            throw new InvalidDataException($"Invalid size for {entry.FullName}; maximum {maximum:N0} bytes.");
        using var source = entry.Open();
        using var output = new MemoryStream(checked((int)entry.Length));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = source.Read(buffer, 0, buffer.Length);
            if (read <= 0)
                break;
            if (output.Length + read > maximum)
                throw new InvalidDataException("Oversized package entry: " + entry.FullName);
            output.Write(buffer, 0, read);
        }
        if (output.Length != entry.Length)
            throw new InvalidDataException("Incomplete package entry: " + entry.FullName);
        return output.ToArray();
    }

    private SelectedFiles SelectFiles()
    {
        var parent = Directory.GetParent(_audioDirectory)?.FullName;
        if (parent is not null && File.Exists(Path.Combine(parent, ".lan-test-writing")))
            throw new InvalidOperationException("LAN test data is being refreshed; retry shortly.");
        if (!Directory.Exists(_audioDirectory))
            throw new DirectoryNotFoundException("Not an export directory: " + _audioDirectory);
        if (!Directory.Exists(_chartDirectory))
            throw new DirectoryNotFoundException("Not an export directory: " + _chartDirectory);

        var music = Directory.EnumerateFiles(_audioDirectory, "*", SearchOption.TopDirectoryOnly)
            .Where(path => string.Equals(Path.GetExtension(path), ".opus", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            .FirstOrDefault();
        if (music is null)
            throw new InvalidDataException("No .opus file in audio directory: " + _audioDirectory);

        var charts = new Dictionary<string, string>(StringComparer.Ordinal);
        string? judgments = null;
        foreach (var scan in new[] { _chartDirectory, Path.Combine(_chartDirectory, "charts") })
        {
            if (!Directory.Exists(scan))
                continue;
            foreach (var path in Directory.EnumerateFiles(scan, "*", SearchOption.TopDirectoryOnly)
                         .OrderBy(item => Path.GetFileName(item), StringComparer.OrdinalIgnoreCase)
                         .ThenBy(item => Path.GetFileName(item), StringComparer.Ordinal))
            {
                var name = Path.GetFileName(path);
                if (string.Equals(name, "judgments.json", StringComparison.Ordinal) && judgments is null)
                    judgments = path;
                var match = ChartNamePattern.Match(name);
                if (match.Success && !charts.ContainsKey(match.Groups[1].Value))
                    charts.Add(match.Groups[1].Value, path);
            }
        }
        if (charts.Count == 0)
            throw new InvalidDataException("No easy/normal/hard/expert/sc .ares chart in chart directory: " + _chartDirectory);
        var workspace = Directory.GetParent(_audioDirectory)?.FullName;
        var metadataPath = workspace is not null ? Path.Combine(workspace, "metadata.bin") : null;
        if (metadataPath is not null && !File.Exists(metadataPath))
            metadataPath = null;
        return new SelectedFiles(music, charts, judgments, metadataPath);
    }

    private static string GetIdentity(SelectedFiles selected)
    {
        var builder = new StringBuilder();
        AppendFileIdentity(builder, selected.MusicPath);
        foreach (var path in selected.ChartPaths.Values)
            AppendFileIdentity(builder, path);
        if (selected.JudgmentsPath is not null)
            AppendFileIdentity(builder, selected.JudgmentsPath);
        if (selected.MetadataPath is not null)
            AppendFileIdentity(builder, selected.MetadataPath);
        return builder.ToString();
    }

    private static void AppendFileIdentity(StringBuilder builder, string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("Export file disappeared while checking it.", path);
        builder.Append(Path.GetFullPath(path)).Append('\0')
            .Append(info.Length.ToString(CultureInfo.InvariantCulture)).Append('\0')
            .Append(info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\0')
            .Append(info.CreationTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n');
    }

    private PreparedPackage LoadPackage(SelectedFiles selected, string beforeIdentity)
    {
        var musicRaw = ReadExport(selected.MusicPath, MaxMusicBytes);
        var music = PrepareMusic(musicRaw);

        var charts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (difficulty, path) in selected.ChartPaths)
        {
            var chart = ReadExport(path, MaxChartBytes);
            if (chart.Length < 16)
                throw new InvalidDataException($"charts/{difficulty}.ares is too short.");
            charts[difficulty] = chart;
        }
        var judgments = selected.JudgmentsPath is null
            ? new Dictionary<string, JudgmentWindow>(StringComparer.Ordinal)
            : ReadJudgments(selected.JudgmentsPath);
        byte[]? metadataPacket = null;
        if (selected.MetadataPath is not null)
        {
            try
            {
                var candidate = ReadExport(selected.MetadataPath, MaxMetadataPacketBytes);
                LanEditorTestMetadataPacket.Validate(candidate);
                metadataPacket = candidate;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                _log("Live difficulty-screen metadata unavailable: " + ex.Message);
            }
        }
        if (!string.Equals(GetIdentity(SelectFiles()), beforeIdentity, StringComparison.Ordinal))
            throw new InvalidDataException("Exports changed while reading; wait for the editor to finish.");
        return new PreparedPackage(selected.MusicPath, beforeIdentity, music, charts, judgments, metadataPacket);
    }


    private byte[] PrepareMusic(byte[] musicRaw)
    {
        var digest = SHA256.HashData(musicRaw);
        lock (_musicCacheSync)
        {
            if (_cachedMusicDigest is not null && _cachedMusic is not null &&
                _cachedMusicDigest.AsSpan().SequenceEqual(digest))
                return _cachedMusic!;

            byte[] prepared;
            if (musicRaw.AsSpan().StartsWith("OggS"u8))
                prepared = LanGameResourceOpus.Encode(musicRaw);
            else
            {
                LanGameResourceOpus.ValidateGameResource(musicRaw);
                prepared = musicRaw;
            }
            _cachedMusicDigest = digest;
            _cachedMusic = prepared;
            return prepared;
        }
    }

    private static byte[] ReadExport(string path, int maximum)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < 1 || info.Length > maximum)
            throw new InvalidDataException($"Invalid export size: {Path.GetFileName(path)} (maximum {maximum:N0} bytes).");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < 1 || stream.Length > maximum)
            throw new InvalidDataException($"Invalid export size: {Path.GetFileName(path)}.");
        var bytes = new byte[checked((int)stream.Length)];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = stream.Read(bytes, offset, bytes.Length - offset);
            if (read == 0)
                throw new InvalidDataException("Incomplete export: " + Path.GetFileName(path));
            offset += read;
        }
        return bytes;
    }

    private static Dictionary<string, JudgmentWindow> ReadJudgments(string path)
    {
        using var document = JsonDocument.Parse(ReadExport(path, MaxJudgmentsBytes));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("judgments.json must contain an object.");
        var result = new Dictionary<string, JudgmentWindow>(StringComparer.Ordinal);
        var seenDifficulties = new HashSet<string>(StringComparer.Ordinal);
        foreach (var difficultyProperty in document.RootElement.EnumerateObject())
        {
            var difficulty = difficultyProperty.Name;
            if (!Difficulties.Contains(difficulty, StringComparer.Ordinal))
                throw new InvalidDataException("Unknown judgment difficulty: " + difficulty);
            if (!seenDifficulties.Add(difficulty))
                throw new InvalidDataException("Duplicate judgment difficulty: " + difficulty);
            if (difficultyProperty.Value.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{difficulty}: supply perfect_plus, perfect and good.");

            var values = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var property in difficultyProperty.Value.EnumerateObject())
            {
                if (!values.TryAdd(property.Name, 0))
                    throw new InvalidDataException($"Duplicate judgment window: {property.Name}");
                if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var number))
                    throw new InvalidDataException($"{difficulty}: judgment windows must be integers.");
                values[property.Name] = number;
            }
            if (values.Count != 3 || TimingKeys.Any(key => !values.ContainsKey(key)))
                throw new InvalidDataException($"{difficulty}: supply perfect_plus, perfect and good.");
            var windows = new JudgmentWindow(values["perfect_plus"], values["perfect"], values["good"]);
            if (windows.PerfectPlus < 1 || windows.PerfectPlus > windows.Perfect ||
                windows.Perfect > windows.Good || windows.Good < 1)
                throw new InvalidDataException($"{difficulty}: require 1 <= Perfect+ <= Perfect <= Good <= 2147483647.");
            result[difficulty] = windows;
        }
        return result;
    }

    private void HandleClient(TcpClient client)
    {
        string peer = "unknown";
        NetworkStream? stream = null;
        try
        {
            client.ReceiveTimeout = 30_000;
            client.SendTimeout = 30_000;
            peer = NormalizeAddress(client.Client.RemoteEndPoint is IPEndPoint endpoint ? endpoint.Address : IPAddress.None).ToString();
            stream = client.GetStream();
            var headerBytes = ReadHeaders(stream);
            var headerText = Encoding.ASCII.GetString(headerBytes);
            var lineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
            if (lineEnd <= 0)
            {
                Reply(stream, 400, "Bad Request", "Invalid request", "text/plain; charset=utf-8");
                return;
            }
            var requestLine = headerText[..lineEnd].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (requestLine.Length != 3 || !(requestLine[2] == "HTTP/1.0" || requestLine[2] == "HTTP/1.1"))
            {
                Reply(stream, 400, "Bad Request", "Invalid request", "text/plain; charset=utf-8");
                return;
            }
            if (requestLine[0] is not ("GET" or "DELETE"))
            {
                Reply(stream, 405, "Method Not Allowed", "Method not allowed", "text/plain; charset=utf-8");
                return;
            }

            var release = requestLine[0] == "DELETE";
            var target = requestLine[1];
            var queryIndex = target.IndexOf('?');
            var path = queryIndex >= 0 ? target[..queryIndex] : target;
            var rawQuery = queryIndex >= 0 ? target[(queryIndex + 1)..] : string.Empty;
            if (string.IsNullOrEmpty(path) || !path.StartsWith('/'))
            {
                Reply(stream, 400, "Bad Request", "Invalid request", "text/plain; charset=utf-8");
                return;
            }

            var address = IPAddress.Parse(peer);
            if (!IPAddress.IsLoopback(address) && !IsPrivateAddress(address))
            {
                Reply(stream, 403, "Forbidden", "Private LAN access only", "text/plain; charset=utf-8");
                return;
            }

            var metadataMatch = MetadataPathPattern.Match(path);
            if (metadataMatch.Success)
            {
                if (release)
                    throw new LanRequestException(404, "Unknown LAN resource");
                if (rawQuery.Length != 0)
                    throw new LanRequestException(400, "Metadata takes no query parameters");
                var metadataVersion = int.Parse(metadataMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                var songId = int.Parse(metadataMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                var metadataPacket = GetMetadataPacket(songId, metadataVersion);
                Reply(stream, 200, "OK", metadataPacket, "application/octet-stream");
                return;
            }

            var query = ParseQuery(rawQuery);
            if (path == "/tst-editor/v1/hello" && !release)
            {
                if (query.Count != 1 || !query.TryGetValue("nonce", out var nonceValues) || nonceValues.Count != 1 ||
                    !NoncePattern.IsMatch(nonceValues[0]))
                    throw new LanRequestException(400, "Expected one discovery nonce");
                var body = Encoding.ASCII.GetBytes("TST-EDITOR/1 OFFER " + nonceValues[0]);
                Reply(stream, 200, "OK", body, "text/plain");
                return;
            }

            var availability = AvailabilityPathPattern.Match(path);
            var resourceMatch = ResourcePathPattern.Match(path);
            var packageMatch = PackagePathPattern.Match(path);
            var routeMatch = availability.Success ? availability : resourceMatch.Success ? resourceMatch : packageMatch;
            if (!routeMatch.Success || query.Count != 1 || !query.TryGetValue("play", out var playValues) ||
                playValues.Count != 1 || !PlayIdPattern.IsMatch(playValues[0]))
                throw new LanRequestException(400, "Expected a LAN resource and one 16-digit hexadecimal play ID");

            var song = int.Parse(routeMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            var difficulty = routeMatch.Groups[2].Value;
            var playId = playValues[0];
            if (availability.Success)
            {
                if (release)
                {
                    Release(peer, playId, song, difficulty);
                    Reply(stream, 204, "No Content", Array.Empty<byte>(), "application/json");
                }
                else
                {
                    var reservation = _packagePath is null
                        ? Reserve(peer, playId, song, difficulty)
                        : ReserveTstsPackage(peer, playId, song, difficulty);
                    var body = JsonSerializer.SerializeToUtf8Bytes(reservation);
                    if (!Reply(stream, 200, "OK", body, "application/json"))
                        Release(peer, playId, song, difficulty);
                }
                return;
            }

            if (release)
                throw new LanRequestException(404, "Only availability reservations can be released");
            if (packageMatch.Success)
            {
                if (_packagePath is null)
                    throw new LanRequestException(404, "Complete .tsts package transfer is disabled in LEGACY mode");
                var checksum = routeMatch.Groups[3].Value;
                var package = GetTstsPackage(peer, playId, song, difficulty, checksum);
                Reply(stream, 200, "OK", package, "application/zip");
                return;
            }
            if (_packagePath is not null)
                throw new LanRequestException(404, "Separate chart/music downloads are disabled; request the complete .tsts package");
            var resource = routeMatch.Groups[3].Value;
            var response = GetResource(peer, playId, song, difficulty, resource);
            if (Reply(stream, 200, "OK", response.Body, "application/octet-stream", response.Windows))
                MarkTransferred(peer, playId, resource);
        }
        catch (LanRequestException ex)
        {
            _log($"{peer}: Rejected ({ex.Status}): {ex.Message}");
            if (stream is not null)
                Reply(stream, ex.Status, ReasonPhrase(ex.Status), ex.Message, "text/plain; charset=utf-8");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or FormatException or ArgumentException or JsonException)
        {
            _log($"{peer}: Request failed: {ex.Message}");
            if (stream is not null)
                Reply(stream, 400, "Bad Request", "Invalid request", "text/plain; charset=utf-8");
        }
        finally
        {
            try { stream?.Dispose(); } catch { }
        }
    }

    private static byte[] ReadHeaders(NetworkStream stream)
    {
        const int maxHeaderBytes = 16 * 1024;
        using var buffer = new MemoryStream();
        var chunk = new byte[2048];
        while (buffer.Length < maxHeaderBytes)
        {
            var read = stream.Read(chunk, 0, chunk.Length);
            if (read == 0)
                throw new IOException("Connection closed before HTTP headers were complete.");
            buffer.Write(chunk, 0, read);
            var bytes = buffer.GetBuffer();
            var length = checked((int)buffer.Length);
            for (var i = Math.Max(0, length - read - 3); i <= length - 4; i++)
            {
                if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10)
                    return bytes.AsSpan(0, i + 4).ToArray();
            }
        }
        throw new IOException("HTTP headers are too large.");
    }

    private static Dictionary<string, List<string>> ParseQuery(string rawQuery)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (rawQuery.Length == 0)
            return result;
        foreach (var part in rawQuery.Split('&'))
        {
            var equals = part.IndexOf('=');
            if (equals <= 0)
                throw new LanRequestException(400, "Invalid query string");
            string key;
            string value;
            try
            {
                key = WebUtility.UrlDecode(part[..equals]);
                value = WebUtility.UrlDecode(part[(equals + 1)..]);
            }
            catch (ArgumentException)
            {
                throw new LanRequestException(400, "Invalid query string");
            }
            if (!result.TryGetValue(key, out var values))
                result[key] = values = new List<string>();
            values.Add(value);
            if (result.Sum(item => item.Value.Count) > 2)
                throw new LanRequestException(400, "Too many query fields");
        }
        return result;
    }

    private static bool Reply(NetworkStream stream, int status, string reason, string body, string contentType, JudgmentWindow? windows = null)
        => Reply(stream, status, reason, Encoding.UTF8.GetBytes(body), contentType, windows);

    private static bool Reply(NetworkStream stream, int status, string reason, byte[] body, string contentType, JudgmentWindow? windows = null)
    {
        try
        {
            var builder = new StringBuilder()
                .Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n")
                .Append("Server: TST-LAN/1\r\n")
                .Append("Date: ").Append(DateTime.UtcNow.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n")
                .Append("Content-Type: ").Append(contentType).Append("\r\n")
                .Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n")
                .Append("Cache-Control: no-store\r\nConnection: close\r\n");
            if (windows.HasValue)
            {
                var values = windows.Value.ToArray();
                for (var i = 0; i < TimingHeaders.Length; i++)
                    builder.Append(TimingHeaders[i]).Append(": ").Append(values[i].ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            }
            builder.Append("\r\n");
            var headers = Encoding.ASCII.GetBytes(builder.ToString());
            stream.Write(headers, 0, headers.Length);
            if (body.Length > 0)
                stream.Write(body, 0, body.Length);
            stream.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    private static string ReasonPhrase(int status) => status switch
    {
        204 => "No Content",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        410 => "Gone",
        503 => "Service Unavailable",
        _ => "Error"
    };

    private byte[] GetMetadataPacket(int songId, int metadataVersion)
    {
        if (songId is not (9999991 or 9999992 or 9999993))
            throw new LanRequestException(404, "Unknown Local Test song ID");
        lock (_sync)
        {
            var packet = _packagePath is null ? _current?.MetadataPacket : _currentTsts?.MetadataPacket;
            if (packet is not { Length: > 0 })
                throw new LanRequestException(404, "Complete live metadata is unavailable");
            try
            {
                return LanEditorTestMetadataPacket.BindSongId(packet, songId, metadataVersion);
            }
            catch (InvalidDataException ex)
            {
                throw new LanRequestException(404, "Complete live metadata is unavailable: " + ex.Message);
            }
        }
    }

    private ResourceResponse GetResource(string peer, string playId, int song, string difficulty, string resource)
    {
        if (song is not (9999991 or 9999992 or 9999993) || !Difficulties.Contains(difficulty, StringComparer.Ordinal) ||
            resource is not ("chart.ares" or "music.opus"))
            throw new LanRequestException(404, "Unknown LAN resource");
        var key = (peer, playId);
        lock (_sync)
        {
            var now = Environment.TickCount64;
            Prune(now);
            if (_retired.ContainsKey(key))
                throw new LanRequestException(410, "Play expired; start a new test play");
            if (!_snapshots.TryGetValue(key, out var snapshot))
            {
                string wanted;
                try { wanted = GetIdentity(SelectFiles()); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    throw new LanRequestException(404, "Editor export unavailable: " + ex.Message);
                }
                if (_current is null || !string.Equals(_current.Identity, wanted, StringComparison.Ordinal))
                    throw new LanRequestException(503, "Package is not ready; check the server console");
                if (!_current.Charts.ContainsKey(difficulty))
                    throw new LanRequestException(404, $"No {difficulty} chart; enable fallback explicitly to substitute");
                if (_snapshots.Count >= MaxActivePlays)
                    throw new LanRequestException(503, "Too many active test downloads");
                snapshot = new PlaySnapshot(_current, song, difficulty, difficulty, now, false);
                _snapshots[key] = snapshot;
            }
            if (snapshot.SongId != song || !string.Equals(snapshot.RequestedDifficulty, difficulty, StringComparison.Ordinal))
                throw new LanRequestException(409, "Play ID is already bound to another song or difficulty");
            var package = snapshot.Package;
            if (resource == "chart.ares")
                return new ResourceResponse(package.Charts[snapshot.ChartDifficulty], null);
            package.Judgments.TryGetValue(snapshot.ChartDifficulty, out var timing);
            return new ResourceResponse(package.Music, package.Judgments.ContainsKey(snapshot.ChartDifficulty) ? timing : null);
        }
    }

    private Dictionary<string, object> Reserve(string peer, string playId, int song, string difficulty)
    {
        _ = GetResource(peer, playId, song, difficulty, "music.opus");
        var key = (peer, playId);
        lock (_sync)
        {
            if (!_snapshots.TryGetValue(key, out var snapshot))
                throw new LanRequestException(503, "Play snapshot expired while reserving");
            snapshot = snapshot with { Reserved = true };
            _snapshots[key] = snapshot;
            var chart = snapshot.Package.Charts[snapshot.ChartDifficulty];
            var elapsed = Math.Max(0, Environment.TickCount64 - snapshot.CreatedAtMs);
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["protocol"] = "TST-EDITOR/1",
                ["play"] = playId,
                ["song_id"] = song,
                ["difficulty"] = difficulty,
                ["resolved_difficulty"] = snapshot.ChartDifficulty,
                ["chart_sha256"] = Convert.ToHexString(SHA256.HashData(chart)).ToLowerInvariant(),
                ["music_sha256"] = Convert.ToHexString(SHA256.HashData(snapshot.Package.Music)).ToLowerInvariant(),
                ["expires_in_seconds"] = Math.Max(0, (int)((ReservedPlayLifetimeMs - elapsed) / 1000))
            };
        }
    }

    private Dictionary<string, object> ReserveTstsPackage(string peer, string playId, int song, string difficulty)
    {
        if (song is not (9999991 or 9999992 or 9999993) || !Difficulties.Contains(difficulty, StringComparer.Ordinal))
            throw new LanRequestException(404, "Unknown LAN song or difficulty");
        var key = (peer, playId);
        lock (_sync)
        {
            var now = Environment.TickCount64;
            Prune(now);
            if (_retired.ContainsKey(key))
                throw new LanRequestException(410, "Play expired; start a new test play");
            if (_packageSnapshots.TryGetValue(key, out var existing))
            {
                if (existing.SongId != song || !string.Equals(existing.Difficulty, difficulty, StringComparison.Ordinal))
                    throw new LanRequestException(409, "Play ID is already bound to another song or difficulty");
                return BuildTstsReservation(playId, song, difficulty, existing);
            }

            if (_currentTsts is null)
                throw new LanRequestException(503, "Package is not ready; check the server console");
            if (!_currentTsts.Charts.Contains(difficulty))
                throw new LanRequestException(404, $"No {difficulty} chart in the current .tsts package");
            if (_packageSnapshots.Count >= MaxActivePlays)
                throw new LanRequestException(503, "Too many active test downloads");

            var snapshot = new PackagePlaySnapshot(_currentTsts, song, difficulty, now);
            _packageSnapshots[key] = snapshot;
            return BuildTstsReservation(playId, song, difficulty, snapshot);
        }
    }

    private static Dictionary<string, object> BuildTstsReservation(
        string playId, int song, string difficulty, PackagePlaySnapshot snapshot)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["protocol"] = "TST-EDITOR/1",
            ["play"] = playId,
            ["song_id"] = song,
            ["difficulty"] = difficulty,
            ["resolved_difficulty"] = difficulty,
            ["package_sha256"] = snapshot.Package.Sha256,
            ["expires_in_seconds"] = Math.Max(0, (int)((ReservedPlayLifetimeMs -
                Math.Max(0, Environment.TickCount64 - snapshot.CreatedAtMs)) / 1000))
        };
        if (snapshot.Package.Bpm.HasValue)
            result["bpm"] = snapshot.Package.Bpm.Value;
        if (snapshot.Package.Judgments.TryGetValue(difficulty, out var windows))
            result["judgment_windows_ms"] = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["perfect_plus"] = windows.PerfectPlus,
                ["perfect"] = windows.Perfect,
                ["good"] = windows.Good
            };
        return result;
    }

    private byte[] GetTstsPackage(string peer, string playId, int song, string difficulty, string checksum)
    {
        var key = (peer, playId);
        lock (_sync)
        {
            Prune(Environment.TickCount64);
            if (_retired.ContainsKey(key))
                throw new LanRequestException(410, "Play expired; start a new test play");
            if (!_packageSnapshots.TryGetValue(key, out var snapshot))
                throw new LanRequestException(410, "Package reservation expired; start a new test play");
            if (snapshot.SongId != song || !string.Equals(snapshot.Difficulty, difficulty, StringComparison.Ordinal) ||
                !string.Equals(snapshot.Package.Sha256, checksum, StringComparison.Ordinal))
                throw new LanRequestException(409, "Play ID is bound to another package revision or chart");
            return snapshot.Package.Archive;
        }
    }

    private void Release(string peer, string playId, int song, string difficulty)
    {
        var key = (peer, playId);
        lock (_sync)
        {
            if (_packageSnapshots.TryGetValue(key, out var packageSnapshot) &&
                (packageSnapshot.SongId != song || !string.Equals(packageSnapshot.Difficulty, difficulty, StringComparison.Ordinal)))
                throw new LanRequestException(409, "Play ID is bound to another chart");
            if (_snapshots.TryGetValue(key, out var snapshot) &&
                (snapshot.SongId != song || !string.Equals(snapshot.RequestedDifficulty, difficulty, StringComparison.Ordinal)))
                throw new LanRequestException(409, "Play ID is bound to another chart");
            _packageSnapshots.Remove(key);
            _snapshots.Remove(key);
            _served.Remove(key);
            var now = Environment.TickCount64;
            Prune(now);
            Retire(key, now);
        }
    }

    private void MarkTransferred(string peer, string playId, string resource)
    {
        var key = (peer, playId);
        lock (_sync)
        {
            if (!_snapshots.ContainsKey(key))
                return;
            if (!_served.TryGetValue(key, out var resources))
                _served[key] = resources = new HashSet<string>(StringComparer.Ordinal);
            resources.Add(resource);
            if (resources.Contains("chart.ares") && resources.Contains("music.opus"))
            {
                _snapshots.Remove(key);
                _served.Remove(key);
                Retire(key, Environment.TickCount64);
            }
        }
    }

    private void Prune(long now)
    {
        foreach (var pair in _packageSnapshots.ToArray())
        {
            if (now - pair.Value.CreatedAtMs > ReservedPlayLifetimeMs)
            {
                _packageSnapshots.Remove(pair.Key);
                Retire(pair.Key, now);
            }
        }
        foreach (var pair in _snapshots.ToArray())
        {
            var lifetime = pair.Value.Reserved ? ReservedPlayLifetimeMs : PlayLifetimeMs;
            if (now - pair.Value.CreatedAtMs > lifetime)
            {
                _snapshots.Remove(pair.Key);
                _served.Remove(pair.Key);
                Retire(pair.Key, now);
            }
        }
        foreach (var pair in _retired.ToArray())
        {
            if (now - pair.Value >= RetiredPlayLifetimeMs)
                _retired.Remove(pair.Key);
        }
    }

    private void Retire((string Peer, string PlayId) key, long now)
    {
        _retired[key] = now;
        if (_retired.Count > 512)
        {
            var oldest = _retired.MinBy(pair => pair.Value);
            _retired.Remove(oldest.Key);
        }
    }

    private static bool IsPrivateAddress(IPAddress address)
    {
        address = NormalizeAddress(address);
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 ||
               (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
               (bytes[0] == 192 && bytes[1] == 168);
    }

    private static IPAddress NormalizeAddress(IPAddress address)
        => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private sealed record SelectedFiles(string MusicPath, Dictionary<string, string> ChartPaths, string? JudgmentsPath, string? MetadataPath);
    private sealed record PreparedTstsPackage(
        string Identity,
        byte[] Archive,
        string Sha256,
        HashSet<string> Charts,
        Dictionary<string, JudgmentWindow> Judgments,
        double? Bpm,
        byte[]? MetadataPacket);
    private sealed record PackagePlaySnapshot(PreparedTstsPackage Package, int SongId, string Difficulty, long CreatedAtMs);
    private sealed record PreparedPackage(
        string MusicPath,
        string Identity,
        byte[] Music,
        Dictionary<string, byte[]> Charts,
        Dictionary<string, JudgmentWindow> Judgments,
        byte[]? MetadataPacket);
    private readonly record struct JudgmentWindow(int PerfectPlus, int Perfect, int Good)
    {
        public int[] ToArray() => [PerfectPlus, Perfect, Good];
    }
    private sealed record PlaySnapshot(
        PreparedPackage Package,
        int SongId,
        string RequestedDifficulty,
        string ChartDifficulty,
        long CreatedAtMs,
        bool Reserved);
    private sealed record ResourceResponse(byte[] Body, JudgmentWindow? Windows);
    private sealed class LanRequestException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }
}

