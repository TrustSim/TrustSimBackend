using System.Buffers.Binary;
using TrustSimBackend.Application.Common.Exceptions;

namespace TrustSimBackend.Infrastructure.Services;

// Inspect dimensions without decoding untrusted image data. No server-side rendering is performed.
public static class DisputeImageValidator
{
    public static string Validate(byte[] data)
    {
        var b = data.AsSpan(); int w = 0, h = 0; string type;
        if (b.Length >= 33 && b[..8].SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}) && b.Slice(12,4).SequenceEqual("IHDR"u8))
        {
            w = BinaryPrimitives.ReadInt32BigEndian(b.Slice(16,4)); h = BinaryPrimitives.ReadInt32BigEndian(b.Slice(20,4)); type = "image/png";
        }
        else if (b.Length > 4 && b[0] == 255 && b[1] == 216 && b[^2] == 255 && b[^1] == 217)
        {
            type = "image/jpeg";
            for (int p = 2; p + 8 < b.Length;)
            {
                if (b[p++] != 255) break;
                while (p < b.Length && b[p] == 255) p++;
                if (p + 2 >= b.Length) break;
                int marker = b[p++];
                if (marker == 218 || marker == 217) break;
                if (marker is >= 208 and <= 215 || marker == 1) continue;
                int len = BinaryPrimitives.ReadUInt16BigEndian(b.Slice(p,2));
                if (len < 2 || p + len > b.Length) break;
                if (marker is 192 or 193 or 194 && len >= 7)
                { h = BinaryPrimitives.ReadUInt16BigEndian(b.Slice(p+3,2)); w = BinaryPrimitives.ReadUInt16BigEndian(b.Slice(p+5,2)); break; }
                p += len;
            }
        }
        else if (b.Length >= 30 && b[..4].SequenceEqual("RIFF"u8) && b.Slice(8,4).SequenceEqual("WEBP"u8)
            && BinaryPrimitives.ReadUInt32LittleEndian(b.Slice(4,4)) == b.Length - 8)
        {
            type = "image/webp";
            if (b.Slice(12,4).SequenceEqual("VP8X"u8))
            { w = 1 + b[24] + (b[25] << 8) + (b[26] << 16); h = 1 + b[27] + (b[28] << 8) + (b[29] << 16); }
            else if (b.Slice(12,4).SequenceEqual("VP8L"u8) && b[20] == 47)
            { w = 1 + b[21] + ((b[22] & 63) << 8); h = 1 + (b[22] >> 6) + (b[23] << 2) + ((b[24] & 15) << 10); }
            else if (b.Slice(12,4).SequenceEqual("VP8 "u8) && b.Slice(23,3).SequenceEqual(new byte[] {157,1,42}))
            { w = BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(26,2)) & 16383; h = BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(28,2)) & 16383; }
        }
        else throw new BadRequestException("Chỉ nhận ảnh JPEG, PNG hoặc WebP hợp lệ.");
        if (w <= 0 || h <= 0 || w > 10000 || h > 10000 || (long)w * h > 25_000_000)
            throw new BadRequestException("Ảnh không hợp lệ hoặc vượt 25 megapixel / 10000 pixel mỗi chiều.");
        return type;
    }
}
