namespace Capataz.Core.Artifacts;

/// <summary>The media type of a file, told from its first bytes; the extension never decides.</summary>
public static class MimeSniffer
{
    private const string Unknown = "application/octet-stream";

    public static string Detect(ReadOnlySpan<byte> head, string name)
    {
        if (head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return "image/jpeg";
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8)) return "image/gif";
        if (head.StartsWith("%PDF-"u8)) return "application/pdf";
        if (head.StartsWith("OggS"u8)) return "audio/ogg";

        if (head.StartsWith((ReadOnlySpan<byte>)[0x00, 0x01, 0x00, 0x00]) || head.StartsWith("true"u8)) return "font/ttf";
        if (head.StartsWith("OTTO"u8)) return "font/otf";
        if (head.StartsWith("wOF2"u8)) return "font/woff2";

        if (head.Length >= 12 && head.StartsWith("RIFF"u8))
        {
            var form = head.Slice(8, 4);
            if (form.SequenceEqual("WEBP"u8)) return "image/webp";
            if (form.SequenceEqual("WAVE"u8)) return "audio/wav";
        }

        // ISO base media: the major brand tells video from the still and audio-only formats that share the box.
        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = head.Slice(8, 4);
            if (brand.SequenceEqual("qt  "u8)) return "video/quicktime";
            if (brand.SequenceEqual("M4A "u8)) return "audio/mp4";
            if (brand.StartsWith("iso"u8) || brand.StartsWith("mp4"u8) || brand.StartsWith("avc"u8)
                || brand.SequenceEqual("M4V "u8) || brand.SequenceEqual("dash"u8))
                return "video/mp4";
            return Unknown;
        }

        // EBML: the DocType string in the header separates WebM from other Matroska files.
        if (head.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]))
        {
            if (head.IndexOf("webm"u8) >= 0) return "video/webm";
            if (head.IndexOf("matroska"u8) >= 0) return "video/x-matroska";
            return Unknown;
        }

        if (head.StartsWith("ID3"u8) || IsMp3Frame(head)) return "audio/mpeg";

        return Unknown;
    }

    // Frame sync, a valid MPEG version, layer III, and bitrate and sample rate indexes that exist.
    private static bool IsMp3Frame(ReadOnlySpan<byte> head) =>
        head.Length >= 3
        && head[0] == 0xFF
        && (head[1] & 0xE0) == 0xE0
        && (head[1] & 0x18) != 0x08
        && (head[1] & 0x06) == 0x02
        && (head[2] & 0xF0) != 0xF0
        && (head[2] & 0x0C) != 0x0C;
}
