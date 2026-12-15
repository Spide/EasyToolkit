using System.Runtime.InteropServices;
using Unity.Mathematics;

namespace Easy.BehaviourTree.Jobs
{
    public enum BtTraceKind : byte
    {
        /// <summary>A node finished: Index = node, Status = result, Reason and Data = reason code and values.</summary>
        Node = 0,
        /// <summary>A kernel wrote a blackboard slot: Index = slot, Data = new raw value.</summary>
        Blackboard = 1,
        /// <summary>A kernel emitted an event: Index = event index in this tick, Data = first 16 bytes of the event.</summary>
        Event = 2,
        /// <summary>A utility selector scored a child: Index = child node, Data.x = score.</summary>
        Score = 3,
    }

    /// <summary>One record of a watched agent's trace ring. Node records appear in finish order (post-order).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BtTraceRecord
    {
        public int Tick;
        public short Index;
        public BtStatus Status;
        public BtTraceKind Kind;
        public int Reason;
        public int4 Data;

        public float4 ReasonValues => math.asfloat(Data);
    }

    /// <summary>Header of one traced tick.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BtTraceTick
    {
        public int Tick;
        public double Time;
        public int FirstRecord;
        public int RecordCount;
        public BtStatus Status;
    }

    /// <summary>Ring cursors of one watch slot.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BtWatchHeader
    {
        public int Agent;
        public int Generation;
        public int TicksWritten;
        public int RecordsWritten;
    }

    internal unsafe struct BtTraceSink
    {
        public BtTraceRecord* Records;
        public int RecordCapacity;
        public BtTraceTick* Ticks;
        public int TickCapacity;
        public BtWatchHeader* Header;
        public int Tick;
        public int FirstRecord;
        public byte* EventData;
        public int EventSize;

        public void Begin(int tick)
        {
            Tick = tick;
            FirstRecord = Header->RecordsWritten;
        }

        public void WriteNode(int node, BtStatus status, int reason, float4 values)
        {
            Write(new BtTraceRecord
            {
                Tick = Tick,
                Index = (short)node,
                Status = status,
                Kind = BtTraceKind.Node,
                Reason = reason,
                Data = math.asint(values),
            });
        }

        public void WriteScore(int child, int score)
        {
            Write(new BtTraceRecord
            {
                Tick = Tick,
                Index = (short)child,
                Kind = BtTraceKind.Score,
                Data = new int4(score, 0, 0, 0),
            });
        }

        public void WriteBlackboard(int slot, BtSlot value)
        {
            Write(new BtTraceRecord
            {
                Tick = Tick,
                Index = (short)slot,
                Kind = BtTraceKind.Blackboard,
                Data = value.Raw,
            });
        }

        public void WriteEvent(int eventIndex)
        {
            int4 data = default;
            if (EventData != null)
            {
                byte* source = EventData + eventIndex * EventSize;
                int bytes = math.min(EventSize, 16);
                Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCpy(&data, source, bytes);
            }

            Write(new BtTraceRecord
            {
                Tick = Tick,
                Index = (short)eventIndex,
                Kind = BtTraceKind.Event,
                Data = data,
            });
        }

        public void End(double time, BtStatus status)
        {
            int slot = Header->TicksWritten % TickCapacity;
            Ticks[slot] = new BtTraceTick
            {
                Tick = Tick,
                Time = time,
                FirstRecord = FirstRecord,
                RecordCount = Header->RecordsWritten - FirstRecord,
                Status = status,
            };
            Header->TicksWritten++;
        }

        private void Write(BtTraceRecord record)
        {
            Records[Header->RecordsWritten % RecordCapacity] = record;
            Header->RecordsWritten++;
        }
    }
}
