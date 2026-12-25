using System.Buffers.Binary;
using System.Text;

namespace NzbLeecher.Core;

public sealed record Par2Target(string Name, long Length, byte[] Md5);

/// <summary>Reads the file list of a PAR2 set. Recovery data is skipped, never read.</summary>
public sealed class Par2Set
{
    private static ReadOnlySpan<byte> Magic => "PAR2\0PKT"u8;
    public required string Id { get; init; }
    public long SliceSize { get; private set; }
    public List<string> Sources { get; } = [];
    public Dictionary<string, Par2Target> Targets { get; } = [];

    public static bool IsPar2(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> head = stackalloc byte[8];
            return f.ReadAtLeast(head, 8, false) == 8 && head.SequenceEqual(Magic);
        }
        catch (IOException) { return false; }
    }

    public static List<Par2Set> Read(IEnumerable<string> paths)
    {
        var sets = new Dictionary<string, Par2Set>();
        var header = new byte[64];
        foreach (string path in paths)
        {
            using var f = File.OpenRead(path);
            while (f.Position + 64 <= f.Length)
            {
                long start = f.Position;
                f.ReadExactly(header);
                long length = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
                if (!header.AsSpan(0, 8).SequenceEqual(Magic) || length < 64 || length % 4 != 0 || start + length > f.Length) break;
                string id = Convert.ToHexString(header, 32, 16);
                if (!sets.TryGetValue(id, out var set)) sets[id] = set = new Par2Set { Id = id };
                if (!set.Sources.Contains(path)) set.Sources.Add(path);
                var type = header.AsSpan(48, 16);
                if (length < 1 << 20 && (type.SequenceEqual("PAR 2.0\0Main\0\0\0\0"u8) || type.SequenceEqual("PAR 2.0\0FileDesc"u8)))
                {
                    var body = new byte[length - 64];
                    f.ReadExactly(body);
                    if (type[8] == 'M' && body.Length >= 12) set.SliceSize = BinaryPrimitives.ReadInt64LittleEndian(body);
                    else if (type[8] == 'F' && body.Length > 56)
                        set.Targets[Convert.ToHexString(body, 0, 16)] = new Par2Target(
                            Encoding.UTF8.GetString(body, 56, body.Length - 56).TrimEnd('\0'),
                            BinaryPrimitives.ReadInt64LittleEndian(body.AsSpan(48)), body[16..32]);
                }
                f.Position = start + length;
            }
        }
        return [.. sets.Values.Where(s => s.Targets.Count > 0)];
    }
}
