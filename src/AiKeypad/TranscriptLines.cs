using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AiKeypad;

internal readonly record struct TranscriptIdentity(uint Volume, ulong Index, long Created)
{
    internal static TranscriptIdentity From(FileStream file)
    {
        if (!GetFileInformationByHandle(file.SafeFileHandle, out var info)) throw new IOException("Unable to identify transcript.");
        return new(info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow,
            ((long)info.CreatedHigh << 32) | info.CreatedLow);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, ModifiedLow, ModifiedHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfo info);
}

// What a file looked like before a cursor's offset: a hash of its first 4 KB and of the 256 bytes just before the offset.
// A file truncated in place and rewritten past the old offset keeps its identity and length but not these bytes.
internal sealed record TranscriptAnchor(int HeadLength, string Head, string Tail)
{
    private const int HeadBytes = 4096, TailBytes = 256;
    internal static TranscriptAnchor Compute(FileStream file, long offset)
    {
        var head = (int)Math.Min(HeadBytes, Math.Max(0, offset)); var tail = (int)Math.Min(TailBytes, Math.Max(0, offset));
        return new(head, Hash(file, 0, head), Hash(file, offset - tail, tail));
    }
    internal static bool Holds(FileStream file, long offset, TranscriptAnchor? saved) =>
        saved is not null && offset >= 0 && file.Length >= offset && Compute(file, offset) == saved;
    private static string Hash(FileStream file, long start, int length)
    {
        if (length <= 0) return "";
        var buffer = new byte[length]; var read = 0;
        while (read < length) { var n = RandomAccess.Read(file.SafeFileHandle, buffer.AsSpan(read), start + read); if (n == 0) break; read += n; }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(buffer.AsSpan(0, read)))[..16];
    }
}

internal sealed class TranscriptLines(long offset = 0, bool skipFirst = false)
{
    internal delegate void Line(ReadOnlySpan<byte> bytes, bool oversized);
    internal long Offset { get; private set; } = offset;
    internal long CompleteOffset { get; private set; } = offset;
    private byte[]? _partial;
    private int _length;
    private bool _discard = skipFirst;
    private bool _oversized;

    internal static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);

    // The cursor keeps at most one bounded partial record. Large image lines are
    // discarded in chunks and the next complete line is still processed.
    internal long Read(FileStream file, Line consume, CancellationToken token, long? stopAt = null)
    {
        var length = Math.Min(file.Length, stopAt ?? long.MaxValue);
        if (length <= Offset) return 0;
        file.Position = Offset;
        var initial = Offset;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (Offset < length)
            {
                token.ThrowIfCancellationRequested();
                var count = file.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - Offset)));
                if (count == 0) break;
                var bytes = buffer.AsSpan(0, count);
                while (!bytes.IsEmpty)
                {
                    var newline = bytes.IndexOf((byte)'\n');
                    var part = newline < 0 ? bytes : bytes[..newline];
                    if (!_discard)
                    {
                        if (part.Length > WorkMonitorJson.MaxLineBytes - _length)
                        {
                            _oversized = true;
                            _length = 0;
                        }
                        else if (!_oversized && newline >= 0 && _length == 0)
                            consume(part, false);
                        else if (!_oversized)
                        {
                            _partial ??= ArrayPool<byte>.Shared.Rent(WorkMonitorJson.MaxLineBytes);
                            part.CopyTo(_partial.AsSpan(_length));
                            _length += part.Length;
                            if (newline >= 0) consume(_partial.AsSpan(0, _length), false);
                        }
                        if (newline >= 0 && _oversized) consume([], true);
                    }
                    var used = part.Length + (newline >= 0 ? 1 : 0);
                    Offset += used;
                    bytes = bytes[used..];
                    if (newline < 0) continue;
                    CompleteOffset = Offset;
                    _length = 0;
                    _discard = _oversized = false;
                }
            }
            return Offset - initial;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            if (_length == 0 && _partial is { } partial)
            {
                ArrayPool<byte>.Shared.Return(partial, clearArray: true);
                _partial = null;
            }
        }
    }
}
