using System.Buffers.Binary;
using System.Numerics;

namespace Syno.Files;

/// <summary>The default 32-byte BLAKE3 hash, following the reference implementation of the BLAKE3 paper.</summary>
/// <remarks>
/// Input is split into 1,024-byte chunks of 64-byte blocks. Each finished chunk's chaining value joins a stack
/// that merges pairs into parent nodes, so the stack holds one value for each set bit of the chunk count.
/// A chunk or a block is finished only when more input arrives, because the last one is compressed as the root.
/// </remarks>
internal sealed class Blake3Hasher : ChecksumHasher
{
    private const int BlockLength = 64;
    private const int ChunkLength = 1024;
    private const uint ChunkStart = 1;
    private const uint ChunkEnd = 2;
    private const uint Parent = 4;
    private const uint Root = 8;
    // 2^54 chunks cover the 2^64-byte input limit.
    private const int MaxDepth = 54;
    private static readonly uint[] InitialValue =
        [0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19];
    private static readonly byte[] Permutation = [2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8];

    private readonly uint[] _chunkValue = new uint[8];
    private readonly byte[] _block = new byte[BlockLength];
    private readonly uint[] _stack = new uint[MaxDepth * 8];
    private int _blockLength;
    private int _blocksCompressed;
    private ulong _chunkCounter;
    private int _stackLength;

    internal Blake3Hasher() => InitialValue.CopyTo(_chunkValue, 0);

    internal override void Append(ReadOnlySpan<byte> data)
    {
        Span<uint> block = stackalloc uint[16];
        Span<uint> words = stackalloc uint[16];
        while (!data.IsEmpty)
        {
            if (_blocksCompressed * BlockLength + _blockLength == ChunkLength)
            {
                ReadWords(_block, block);
                Compress(_chunkValue, block, _chunkCounter, (uint)_blockLength, StartFlag() | ChunkEnd, words);
                PushChunk(words[..8], _chunkCounter + 1);
                StartChunk(_chunkCounter + 1);
            }
            var room = ChunkLength - _blocksCompressed * BlockLength - _blockLength;
            var taken = Math.Min(room, data.Length);
            AppendToChunk(data[..taken]);
            data = data[taken..];
        }
    }

    internal override byte[] Finish()
    {
        var output = ChunkOutput();
        Span<uint> right = stackalloc uint[8];
        for (var index = _stackLength - 1; index >= 0; index--)
        {
            output.ChainingValue(right);
            output = ParentOutput(_stack.AsSpan(index * 8, 8), right);
        }

        Span<uint> words = stackalloc uint[16];
        Compress(output.Input, output.Block, 0, output.Length, output.Flags | Root, words);
        var result = new byte[32];
        for (var index = 0; index < 8; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(index * 4), words[index]);
        _stackLength = 0;
        StartChunk(0);
        return result;
    }

    private void AppendToChunk(ReadOnlySpan<byte> data)
    {
        Span<uint> block = stackalloc uint[16];
        Span<uint> words = stackalloc uint[16];
        while (!data.IsEmpty)
        {
            if (_blockLength == BlockLength)
            {
                ReadWords(_block, block);
                Compress(_chunkValue, block, _chunkCounter, BlockLength, StartFlag(), words);
                words[..8].CopyTo(_chunkValue);
                _blocksCompressed++;
                _blockLength = 0;
                Array.Clear(_block);
            }
            var taken = Math.Min(BlockLength - _blockLength, data.Length);
            data[..taken].CopyTo(_block.AsSpan(_blockLength));
            _blockLength += taken;
            data = data[taken..];
        }
    }

    private uint StartFlag() => _blocksCompressed == 0 ? ChunkStart : 0;

    private void StartChunk(ulong counter)
    {
        InitialValue.CopyTo(_chunkValue, 0);
        Array.Clear(_block);
        _blockLength = 0;
        _blocksCompressed = 0;
        _chunkCounter = counter;
    }

    private Output ChunkOutput()
    {
        var block = new uint[16];
        ReadWords(_block, block);
        return new([.. _chunkValue], block, _chunkCounter, (uint)_blockLength, StartFlag() | ChunkEnd);
    }

    /// <summary>Merges completed subtrees while the chunk count is even, then keeps the result.</summary>
    private void PushChunk(ReadOnlySpan<uint> value, ulong chunks)
    {
        Span<uint> merged = stackalloc uint[8];
        Span<uint> block = stackalloc uint[16];
        Span<uint> words = stackalloc uint[16];
        value.CopyTo(merged);
        while ((chunks & 1) == 0)
        {
            _stackLength--;
            _stack.AsSpan(_stackLength * 8, 8).CopyTo(block);
            merged.CopyTo(block[8..]);
            Compress(InitialValue, block, 0, BlockLength, Parent, words);
            words[..8].CopyTo(merged);
            chunks >>= 1;
        }
        merged.CopyTo(_stack.AsSpan(_stackLength * 8, 8));
        _stackLength++;
    }

    private static Output ParentOutput(ReadOnlySpan<uint> left, ReadOnlySpan<uint> right)
    {
        var block = new uint[16];
        left.CopyTo(block);
        right.CopyTo(block.AsSpan(8));
        return new(InitialValue, block, 0, BlockLength, Parent);
    }

    private static void ReadWords(ReadOnlySpan<byte> bytes, Span<uint> words)
    {
        for (var index = 0; index < 16; index++)
            words[index] = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(index * 4)..]);
    }

    private static void Compress(ReadOnlySpan<uint> value, ReadOnlySpan<uint> block, ulong counter, uint length, uint flags,
        Span<uint> output)
    {
        Span<uint> state = stackalloc uint[16];
        value.CopyTo(state);
        InitialValue.AsSpan(0, 4).CopyTo(state[8..]);
        state[12] = (uint)counter;
        state[13] = (uint)(counter >> 32);
        state[14] = length;
        state[15] = flags;

        Span<uint> message = stackalloc uint[16];
        Span<uint> permuted = stackalloc uint[16];
        block.CopyTo(message);
        for (var round = 0; round < 7; round++)
        {
            Mix(state, 0, 4, 8, 12, message[0], message[1]);
            Mix(state, 1, 5, 9, 13, message[2], message[3]);
            Mix(state, 2, 6, 10, 14, message[4], message[5]);
            Mix(state, 3, 7, 11, 15, message[6], message[7]);
            Mix(state, 0, 5, 10, 15, message[8], message[9]);
            Mix(state, 1, 6, 11, 12, message[10], message[11]);
            Mix(state, 2, 7, 8, 13, message[12], message[13]);
            Mix(state, 3, 4, 9, 14, message[14], message[15]);
            if (round == 6)
                break;
            for (var index = 0; index < 16; index++)
                permuted[index] = message[Permutation[index]];
            permuted.CopyTo(message);
        }

        for (var index = 0; index < 8; index++)
        {
            state[index] ^= state[index + 8];
            state[index + 8] ^= value[index];
        }
        state.CopyTo(output);
    }

    private static void Mix(Span<uint> state, int a, int b, int c, int d, uint x, uint y)
    {
        state[a] = state[a] + state[b] + x;
        state[d] = BitOperations.RotateRight(state[d] ^ state[a], 16);
        state[c] = state[c] + state[d];
        state[b] = BitOperations.RotateRight(state[b] ^ state[c], 12);
        state[a] = state[a] + state[b] + y;
        state[d] = BitOperations.RotateRight(state[d] ^ state[a], 8);
        state[c] = state[c] + state[d];
        state[b] = BitOperations.RotateRight(state[b] ^ state[c], 7);
    }

    /// <summary>A node whose last compression waits until it is known whether the node is the root.</summary>
    private readonly record struct Output(uint[] Input, uint[] Block, ulong Counter, uint Length, uint Flags)
    {
        internal void ChainingValue(Span<uint> value)
        {
            Span<uint> words = stackalloc uint[16];
            Compress(Input, Block, Counter, Length, Flags, words);
            words[..8].CopyTo(value);
        }
    }
}
