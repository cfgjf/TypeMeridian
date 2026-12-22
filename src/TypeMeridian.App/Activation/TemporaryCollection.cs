using System.Buffers.Binary;
using System.IO;

namespace TypeMeridian.App;

internal static class TemporaryCollection
{
    private const uint Version1 = 0x00010000;
    private const uint OpenTypeCff = 0x4F54544F; // OTTO

    // GDI 在同一集合里不一定能同时加载两种轮廓。读签名分批，兼容扩展名为 TTF 的原生集合。
    internal static (uint Format, long Length) Inspect(string path)
    {
        using var input = File.OpenRead(path);
        Span<byte> header = stackalloc byte[4];
        input.ReadExactly(header);
        uint format = BinaryPrimitives.ReadUInt32BigEndian(header);
        return format is Version1 or OpenTypeCff ? (format, input.Length) : default;
    }

    internal static void Write(Stream output, IReadOnlyList<string> paths, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        WriteCollection(output, paths.Count, (i, buffer) =>
        {
            token.ThrowIfCancellationRequested();
            using var input = File.OpenRead(paths[i]);
            CopyFace(input, input.Length, output, buffer, token);
        });
        token.ThrowIfCancellationRequested();
    }

    internal static void WriteSubset(Stream output, string activePath, IReadOnlyList<int> indices)
    {
        // 只处理本类生成的集合。每个成员独占从目录到下一目录的连续区间，
        // 因此能保留启用时的原始版本，不必重新访问用户的字体目录。
        using var input = File.OpenRead(activePath);
        Span<byte> header = stackalloc byte[12];
        input.ReadExactly(header);
        int count = BinaryPrimitives.ReadInt32BigEndian(header[8..]);
        if (!header[..4].SequenceEqual("ttcf"u8) || BinaryPrimitives.ReadUInt32BigEndian(header[4..]) != Version1
            || count <= 0 || count > (input.Length - 12) / 4)
            throw new InvalidDataException("临时字体集合头无效");

        var offsets = new long[count + 1];
        for (int i = 0; i < count; i++)
        {
            input.ReadExactly(header[..4]);
            offsets[i] = BinaryPrimitives.ReadUInt32BigEndian(header);
        }
        offsets[count] = input.Length;
        WriteCollection(output, indices.Count, (i, buffer) =>
        {
            int index = indices[i];
            if ((uint)index >= count || offsets[index] < 12 + 4L * count || offsets[index + 1] > input.Length)
                throw new InvalidDataException("临时字体集合中的成员位置无效");
            input.Position = offsets[index];
            CopyFace(input, offsets[index + 1] - offsets[index], output, buffer, default);
        });
    }

    private static void WriteCollection(Stream output, int count, Action<int, byte[]> writeFace)
    {
        if (count == 0) throw new InvalidDataException("字体集合不能为空");
        var header = new byte[12 + 4 * count];
        "ttcf"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), Version1);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), count);
        output.Position = header.Length;

        var buffer = new byte[64 * 1024];
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12 + 4 * i), (uint)output.Position);
            writeFace(i, buffer);
            while (output.Position % 4 != 0) output.WriteByte(0);
        }
        long end = output.Position;
        output.Position = 0;
        output.Write(header);
        output.Position = end;
    }

    private static void CopyFace(Stream input, long length, Stream output, byte[] buffer, CancellationToken token)
    {
        long start = input.Position;
        if (length < 12 || output.Position + length > uint.MaxValue)
            throw new InvalidDataException("字体成员长度超出范围");

        // SFNT 的 12 字节头与每项 16 字节的表目录都在首块内。
        var first = buffer.AsSpan(0, (int)Math.Min(length, buffer.Length));
        input.ReadExactly(first);
        uint version = BinaryPrimitives.ReadUInt32BigEndian(first);
        int tables = BinaryPrimitives.ReadUInt16BigEndian(first[4..]);
        int directorySize = 12 + 16 * tables;
        if (version is not (Version1 or OpenTypeCff) || tables == 0 || directorySize > first.Length)
            throw new InvalidDataException("只支持单字面的 TTF 或 OTF 文件");

        // TTC 表偏移从整个文件的起点计算。只改目录中的 offset，表内容和长度原样保留。
        for (int i = 0; i < tables; i++)
        {
            var entry = first.Slice(12 + 16 * i, 16);
            long relative = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]) - start;
            uint size = BinaryPrimitives.ReadUInt32BigEndian(entry[12..]);
            if (relative < directorySize || relative % 4 != 0 || relative + size > length)
                throw new InvalidDataException("字体表位置或长度无效");
            BinaryPrimitives.WriteUInt32BigEndian(entry[8..], (uint)(output.Position + relative));
        }
        output.Write(first);
        for (long remaining = length - first.Length; remaining > 0;)
        {
            token.ThrowIfCancellationRequested();
            var block = buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length));
            input.ReadExactly(block);
            output.Write(block);
            remaining -= block.Length;
        }
    }
}
