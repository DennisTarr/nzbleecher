using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace NzbLeecher.Core;

/// <summary>MD5 over the contiguous finished start of a file, so PAR2 needs no second pass over intact files.</summary>
internal sealed class FileHasher : IDisposable
{
    private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
    private int _next;
    private long _position;

    public void Advance(NzbFile file, SafeFileHandle handle, Segment current, ReadOnlySpan<byte> data)
    {
        byte[]? temp = null;
        while (_next < file.Segments.Length && file.Segments[_next] is { State: SegmentState.Done } s && s.Offset == _position)
        {
            if (s == current && data.Length == s.Length) _md5.AppendData(data);
            else
            {
                if (temp is null || temp.Length < s.Length) temp = new byte[s.Length];
                int read = 0;
                while (read < s.Length)
                {
                    int n = RandomAccess.Read(handle, temp.AsSpan(read, s.Length - read), s.Offset + read);
                    if (n == 0) return;
                    read += n;
                }
                _md5.AppendData(temp, 0, s.Length);
            }
            _position += s.Length;
            _next++;
        }
    }

    public byte[]? Finish(NzbFile file) => _next == file.Segments.Length ? _md5.GetHashAndReset() : null;
    public void Dispose() => _md5.Dispose();
}
