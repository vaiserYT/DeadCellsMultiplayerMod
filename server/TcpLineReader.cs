using System.Buffers;
using System.Text;

namespace DeadCellsMultiplayerMod.Network;

// TCP reads can split a UTF-8 character or include the end of a large world
// transfer followed by more messages. Apply the wire limit to one line only.
internal sealed class TcpLineReader(int maxBytes)
{
    private readonly ArrayBufferWriter<byte> _partial = new();

    internal bool TryRead(ReadOnlySpan<byte> chunk, ref int offset, out string line)
    {
        var remaining = chunk[offset..];
        int end = remaining.IndexOf((byte)'\n');
        var part = end < 0 ? remaining : remaining[..end];
        int length = _partial.WrittenCount + part.Length;
        if (length > maxBytes || (end >= 0 && length == maxBytes))
            throw new InvalidDataException($"Incoming protocol line exceeded {maxBytes} bytes.");

        offset += part.Length;
        if (end < 0)
        {
            if (!part.IsEmpty) _partial.Write(part);
            line = string.Empty;
            return false;
        }

        offset++;
        if (_partial.WrittenCount == 0)
            line = Encoding.UTF8.GetString(part).Trim();
        else
        {
            _partial.Write(part);
            line = Encoding.UTF8.GetString(_partial.WrittenSpan).Trim();
            _partial.ResetWrittenCount();
        }
        return true;
    }
}
