using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Kernel.Runtime;

/// <summary>
/// Records an initial Level 3 binary checkpoint plus per-frame IntentPacket inputs
/// so any simulation run (including mod conflicts or faults) can be deterministically replayed.
/// </summary>
public sealed class SimulationReplayRecorder
{
    private const uint ReplayMagic = 0x50545250; // "PRTP"
    private const int FormatVersion = 1;
    private const int IntentRecordSize = 40;

    private readonly record struct RecordedFrameIntent(ulong FrameNumber, IntentPacket Packet);

    private readonly byte[] _initialRegistrySnapshot;
    private readonly byte[] _initialBlobSnapshot;
    private readonly List<RecordedFrameIntent> _intents = new();

    public int RecordedIntentCount => _intents.Count;
    public ulong LastRecordedFrame { get; private set; }

    private SimulationReplayRecorder(byte[] initialRegistrySnapshot, byte[] initialBlobSnapshot)
    {
        _initialRegistrySnapshot = initialRegistrySnapshot;
        _initialBlobSnapshot = initialBlobSnapshot;
    }

    public static SimulationReplayRecorder CaptureBaseline(SimulationKernel kernel)
    {
        ArgumentNullException.ThrowIfNull(kernel);

        byte[] regBytes = new byte[WorldStateSnapshotCodec.GetRegistrySnapshotSize(kernel.World.Live)];
        if (!WorldStateSnapshotCodec.TryWriteRegistry(kernel.World.Live, regBytes, out _))
        {
            throw new InvalidOperationException("Failed to capture initial WorldStateRegistry snapshot.");
        }

        byte[] blobBytes = new byte[WorldStateSnapshotCodec.GetBlobArenaSnapshotSize(kernel.BlobArena)];
        if (!WorldStateSnapshotCodec.TryWriteBlobArena(kernel.BlobArena, blobBytes, out _))
        {
            throw new InvalidOperationException("Failed to capture initial UnmanagedBlobArena snapshot.");
        }

        return new SimulationReplayRecorder(regBytes, blobBytes);
    }

    public void RecordFrame(ulong frameNumber, ReadOnlySpan<IntentPacket> intents)
    {
        if (frameNumber > LastRecordedFrame)
        {
            LastRecordedFrame = frameNumber;
        }

        for (int i = 0; i < intents.Length; i++)
        {
            _intents.Add(new RecordedFrameIntent(frameNumber, intents[i]));
        }
    }

    public FrameExecutionReport ReplayTo(SimulationKernel targetKernel, Action<string>? traceLog = null)
    {
        ArgumentNullException.ThrowIfNull(targetKernel);

        if (!WorldStateSnapshotCodec.TryRestoreRegistry(_initialRegistrySnapshot, targetKernel.World.Live))
        {
            throw new InvalidOperationException("Replay failed: incompatible or corrupted registry snapshot.");
        }

        if (!WorldStateSnapshotCodec.TryRestoreBlobArena(_initialBlobSnapshot, targetKernel.BlobArena))
        {
            throw new InvalidOperationException("Replay failed: incompatible or corrupted blob arena snapshot.");
        }

        // Rebuild EntityStateDirectory tracking for all restored non-empty pages
        for (uint pageId = 0; pageId < (uint)targetKernel.World.Live.Capacity; pageId++)
        {
            MemoryPage page = targetKernel.World.Live.GetPage(pageId);
            if (page.EntityId != 0)
            {
                targetKernel.Directory.RegisterExistingPage(pageId);
            }
        }

        targetKernel.World.SyncStandby();

        FrameExecutionReport lastReport = default;
        var frameBuffer = new List<IntentPacket>(8);
        int cursor = 0;

        for (ulong frame = 1; frame <= LastRecordedFrame; frame++)
        {
            frameBuffer.Clear();
            while (cursor < _intents.Count && _intents[cursor].FrameNumber == frame)
            {
                frameBuffer.Add(_intents[cursor].Packet);
                cursor++;
            }

            Span<IntentPacket> span = frameBuffer.Count == 0
                ? Span<IntentPacket>.Empty
                : System.Runtime.InteropServices.CollectionsMarshal.AsSpan(frameBuffer);

            lastReport = targetKernel.StepFrame(span, traceLog);
        }

        return lastReport;
    }

    public byte[] ToBytes()
    {
        int totalSize =
            24 + // Magic(4) + Version(4) + LastFrame(8) + RegLen(4) + BlobLen(4)
            _initialRegistrySnapshot.Length +
            _initialBlobSnapshot.Length +
            4 + // IntentCount(4)
            (_intents.Count * IntentRecordSize);

        byte[] output = new byte[totalSize];
        Span<byte> span = output;
        int offset = 0;

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset, 4), ReplayMagic);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), FormatVersion);
        offset += 4;
        BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset, 8), LastRecordedFrame);
        offset += 8;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), _initialRegistrySnapshot.Length);
        offset += 4;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), _initialBlobSnapshot.Length);
        offset += 4;

        _initialRegistrySnapshot.CopyTo(span.Slice(offset, _initialRegistrySnapshot.Length));
        offset += _initialRegistrySnapshot.Length;

        _initialBlobSnapshot.CopyTo(span.Slice(offset, _initialBlobSnapshot.Length));
        offset += _initialBlobSnapshot.Length;

        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(offset, 4), _intents.Count);
        offset += 4;

        for (int i = 0; i < _intents.Count; i++)
        {
            RecordedFrameIntent item = _intents[i];
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset, 8), item.FrameNumber);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset + 8, 4), item.Packet.Verb.Value);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset + 12, 8), item.Packet.SourceEntityId);
            BinaryPrimitives.WriteUInt64LittleEndian(span.Slice(offset + 20, 8), item.Packet.TargetEntityId);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(offset + 28, 8), BitConverter.DoubleToInt64Bits(item.Packet.BaseValue));
            span[offset + 36] = item.Packet.CascadeDepth;
            offset += IntentRecordSize;
        }

        return output;
    }

    public static bool TryFromBytes(ReadOnlySpan<byte> source, out SimulationReplayRecorder? recorder)
    {
        recorder = null;
        if (source.Length < 28)
        {
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(0, 4));
        int version = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(4, 4));
        if (magic != ReplayMagic || version != FormatVersion)
        {
            return false;
        }

        ulong lastFrame = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(8, 8));
        int regLen = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(16, 4));
        int blobLen = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(20, 4));

        if (regLen <= 0 || blobLen <= 0 || 24L + regLen + blobLen + 4L > source.Length)
        {
            return false;
        }

        int offset = 24;
        byte[] regBytes = source.Slice(offset, regLen).ToArray();
        offset += regLen;
        byte[] blobBytes = source.Slice(offset, blobLen).ToArray();
        offset += blobLen;

        int intentCount = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, 4));
        offset += 4;

        if (intentCount < 0 || offset + ((long)intentCount * IntentRecordSize) != source.Length)
        {
            return false;
        }

        var result = new SimulationReplayRecorder(regBytes, blobBytes)
        {
            LastRecordedFrame = lastFrame
        };

        for (int i = 0; i < intentCount; i++)
        {
            ulong frameNum = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset, 8));
            uint verbId = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(offset + 8, 4));
            ulong src = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset + 12, 8));
            ulong dst = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset + 20, 8));
            double baseVal = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(source.Slice(offset + 28, 8)));
            byte cascade = source[offset + 36];

            result._intents.Add(new RecordedFrameIntent(
                frameNum,
                IntentPacket.Create(new VerbId(verbId), src, dst, baseVal, cascade)));

            offset += IntentRecordSize;
        }

        recorder = result;
        return true;
    }
}
