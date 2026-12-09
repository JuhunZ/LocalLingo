using System.Diagnostics;
using System.IO;
using System.Text;

namespace LocalLingo.Services;

public sealed record GgufSummary(string Architecture, int BlockCount, string ModelName, string? SizeLabel);

/// <summary>只读 GGUF 头部元数据（不加载模型），用于告诉用户这个模型最多能卸载多少层到 GPU。</summary>
public static class GgufReader
{
    private const uint GgufMagic = 0x46554747; // "GGUF"

    private enum ValueType : uint
    {
        UInt8 = 0,
        Int8 = 1,
        UInt16 = 2,
        Int16 = 3,
        UInt32 = 4,
        Int32 = 5,
        Float32 = 6,
        Bool = 7,
        String = 8,
        Array = 9,
        UInt64 = 10,
        Int64 = 11,
        Float64 = 12
    }

    public static GgufSummary? TryRead(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8);

            if (reader.ReadUInt32() != GgufMagic) return null;

            var version = reader.ReadUInt32();
            if (version is < 1 or > 3) return null;

            // 头部：magic + version + tensor_count + kv_count
            if (version == 1)
            {
                reader.ReadUInt32(); // tensor_count
            }
            else
            {
                reader.ReadUInt64();
            }
            long kvCount = version == 1 ? reader.ReadUInt32() : (long)reader.ReadUInt64();
            if (kvCount is < 0 or > 200_000) return null;

            string? architecture = null;
            string? name = null;
            string? sizeLabel = null;
            var blockCount = 0;

            var limit = Stopwatch.StartNew();

            for (long i = 0; i < kvCount; i++)
            {
                var key = ReadString(reader);
                if (key == null) return null;

                var type = (ValueType)reader.ReadUInt32();

                switch (key)
                {
                    case "general.architecture":
                        architecture = ReadString(reader);
                        break;
                    case "general.name":
                        name = ReadString(reader);
                        break;
                    case "general.size_label":
                        sizeLabel = ReadString(reader);
                        break;
                    default:
                        if (type == ValueType.UInt32 && key.EndsWith(".block_count", StringComparison.Ordinal))
                        {
                            blockCount = (int)reader.ReadUInt32();
                        }
                        else
                        {
                            SkipValue(reader, type);
                        }

                        break;
                }

                // 拿到层数就够用了，后面的分词表可能有十几万条，没必要继续读
                if (blockCount > 0) break;

                if (limit.ElapsedMilliseconds > 3000) break;
            }

            if (blockCount <= 0 && architecture == null) return null;

            return new GgufSummary(architecture ?? "unknown", blockCount, name ?? "", sizeLabel);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadString(BinaryReader reader)
    {
        var length = reader.ReadUInt64();
        if (length > 8 * 1024 * 1024) return null;

        var bytes = reader.ReadBytes((int)length);
        return bytes.Length == (int)length ? Encoding.UTF8.GetString(bytes) : null;
    }

    private static void SkipValue(BinaryReader reader, ValueType type)
    {
        switch (type)
        {
            case ValueType.UInt8:
            case ValueType.Int8:
            case ValueType.Bool:
                reader.ReadByte();
                break;
            case ValueType.UInt16:
            case ValueType.Int16:
                reader.ReadUInt16();
                break;
            case ValueType.UInt32:
            case ValueType.Int32:
            case ValueType.Float32:
                reader.ReadUInt32();
                break;
            case ValueType.UInt64:
            case ValueType.Int64:
            case ValueType.Float64:
                reader.ReadUInt64();
                break;
            case ValueType.String:
                SkipString(reader);
                break;
            case ValueType.Array:
            {
                var itemType = (ValueType)reader.ReadUInt32();
                var count = reader.ReadUInt64();

                if (count > 50_000_000) return;

                for (ulong i = 0; i < count; i++)
                {
                    if (itemType == ValueType.String)
                    {
                        SkipString(reader);
                    }
                    else
                    {
                        SkipValue(reader, itemType);
                    }
                }

                break;
            }
        }
    }

    private static void SkipString(BinaryReader reader)
    {
        var length = reader.ReadUInt64();
        if (length == 0) return;

        // 直接跳过字节，避免把十几万条词表读进内存
        reader.BaseStream.Seek((long)Math.Min(length, long.MaxValue), SeekOrigin.Current);
    }
}
