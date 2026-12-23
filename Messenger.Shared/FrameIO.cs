using System.Buffers.Binary;
using System.Text;

namespace Messenger.Shared;

/// <summary>
/// Кадры TCP-канала (занятие 1, ТЗ 4.3):
/// 4 байта длины тела (int32, big-endian) + тело (JSON в UTF-8).
/// Ограничение размера тела кадра — 64 КБ (protocol.pdf).
/// </summary>
public static class FrameIO
{
    /// <summary>Максимальный размер тела кадра: 64 КБ.</summary>
    public const int MaxFrameSize = 64 * 1024;

    /// <summary>Записывает кадр: 4 байта длины (big-endian) + тело в UTF-8.</summary>
    public static async Task WriteFrameAsync(Stream stream, string text)
    {
        byte[] body = Encoding.UTF8.GetBytes(text);
        if (body.Length > MaxFrameSize)
            throw new InvalidOperationException(
                $"Кадр слишком большой: {body.Length} байт (предел {MaxFrameSize})");

        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);

        // NetworkStream/MemoryStream записывают весь буфер целиком или бросают исключение
        await stream.WriteAsync(frame);
    }

    /// <summary>
    /// Читает кадр. Возвращает null, если соединение закрыто между кадрами.
    /// Чтение — в цикле до нужного количества байт; некорректная длина
    /// (отрицательная или больше MaxFrameSize) вызывает исключение.
    /// </summary>
    public static async Task<string?> ReadFrameAsync(Stream stream)
    {
        byte[] header = new byte[4];
        int offset = 0;
        while (offset < header.Length)
        {
            int n = await stream.ReadAsync(header.AsMemory(offset));
            if (n == 0)
            {
                if (offset == 0) return null; // закрыто между кадрами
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
