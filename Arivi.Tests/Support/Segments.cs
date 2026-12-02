using System;
using System.Buffers;

namespace Arivi.Tests.Support;

/// <summary>Builds multi-segment sequences, which is what a PipeReader hands the decoder when data arrives in pieces.</summary>
internal static class Segments
{
    public static ReadOnlySequence<byte> Split(byte[] data, int chunkSize)
    {
        if (data.Length == 0)
            return ReadOnlySequence<byte>.Empty;

        Segment first = null, last = null;
        for (int i = 0; i < data.Length; i += chunkSize)
        {
            var part = data.AsMemory(i, Math.Min(chunkSize, data.Length - i));
            if (first is null)
                first = last = new Segment(part);
            else
                last = last.Append(part);
        }

        return new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}
