using System.Buffers.Binary;
using System.Text.Json;

namespace Syno.Index;

internal sealed class Frames(Stream stream)
{
    private const int PrefixLength = sizeof(uint);
    internal const int MaxRequestLength = 1 << 20;
    internal const int MaxReplyLength = 16 << 20;
    private readonly byte[] _prefix = new byte[PrefixLength];

    internal ValueTask SendAsync(ReadOnlyMemory<byte> request, CancellationToken cancellationToken)
    {
        if (request.IsEmpty || request.Length > MaxRequestLength)
            throw new ArgumentOutOfRangeException(nameof(request));

        var frame = new byte[PrefixLength + request.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)request.Length);
        request.CopyTo(frame.AsMemory(PrefixLength));
        return stream.WriteAsync(frame, cancellationToken);
    }

    internal async ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken)
    {
        await stream.ReadExactlyAsync(_prefix, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(_prefix);
        if (length is 0 or > MaxReplyLength)
            throw new InvalidDataException("The index reply has an invalid frame length.");

        var payload = GC.AllocateUninitializedArray<byte>((int)length);
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    internal async ValueTask<JsonDocument> ReceiveControlAsync(CancellationToken cancellationToken)
    {
        var payload = await ReceiveAsync(cancellationToken).ConfigureAwait(false);
        if (payload[0] != 0)
            throw new InvalidDataException("The index returned an unexpected frame type.");

        return JsonDocument.Parse(payload.AsMemory(1));
    }
}
