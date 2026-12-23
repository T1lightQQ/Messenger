using System.Buffers.Binary;
using System.Text;

namespace Messenger.Shared;

public static class FrameIO
{
    public const int MaxFrameSize = 64 * 1024;

    public static async Task WriteFrameAsync(Stream stream, string text)
    {
        byte[] body = Encoding.UTF8.GetBytes(text);
        if (body.Length > MaxFrameSize)
            throw new InvalidOperationException(
                $"Кадр слишком большой: {body.Length} байт (предел {MaxFrameSize})");

        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);

        await stream.WriteAsync(frame);
    }

    public static async Task<string?> ReadFrameAsync(Stream stream)
    {
        byte[] header = new byte[4];
        int offset = 0;
        while (offset < header.Length)
        {
            int n = await stream.ReadAsync(header.AsMemory(offset));
            if (n == 0)
            {
                if (offset == 0) return null;
                throw new EndOfStreamException("Соединение закрыто в середине заголовка кадра");
            }
            offset += n;
        }

        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length < 0 || length > MaxFrameSize)
            throw new IOException($"Некорректная длина кадра: {length} (предел {MaxFrameSize} байт)");

        byte[] body = new byte[length];
        offset = 0;
        while (offset < length)
        {
            int n = await stream.ReadAsync(body.AsMemory(offset));
            if (n == 0)
                throw new EndOfStreamException("Соединение закрыто в середине тела кадра");
            offset += n;
        }

        return Encoding.UTF8.GetString(body);
    }
}
