using System;
using System.Runtime.InteropServices;
using Unity.Mathematics;

namespace Easy.BehaviourTree.Jobs
{
    /// <summary>Node result. Values match the order of the managed <see cref="Result"/> enum.</summary>
    public enum BtStatus : byte
    {
        Success = 0,
        Running = 1,
        Failed = 2,
    }

    public static class BtStatusExtensions
    {
        public static Result ToResult(this BtStatus status)
        {
            switch (status)
            {
                case BtStatus.Success: return Result.SUCCESS;
                case BtStatus.Running: return Result.RUNNING;
                default: return Result.FAILED;
            }
        }

        public static BtStatus ToStatus(this Result result)
        {
            switch (result)
            {
                case Result.SUCCESS: return BtStatus.Success;
                case Result.RUNNING: return BtStatus.Running;
                default: return BtStatus.Failed;
            }
        }
    }

    /// <summary>Node kinds of the flat compiled format. Semantics follow the managed runtime node of the same name.</summary>
    public enum BtNodeKind : byte
    {
        Leaf = 0,
        Sequence = 1,
        Selector = 2,
        Parallel = 3,
        Utility = 4,
        /// <summary>Managed <c>ConditionDecorator</c>: a rule kernel gates the single child.</summary>
        Condition = 5,
        Success = 6,
        Failure = 7,
        Running = 8,
        Repeat = 9,
        Timeout = 10,
        /// <summary>Pass-through node carrying a debug key, name and description (managed <c>NoteProxy</c>).</summary>
        Note = 11,
        /// <summary>Managed <c>RemoveVariable</c>: clears a blackboard slot and succeeds.</summary>
        ClearSlot = 12,
    }

    /// <summary>What a registered kernel computes.</summary>
    public enum BtKernelKind : byte
    {
        /// <summary>Leaf node: returns a <see cref="BtStatus"/> as int.</summary>
        Leaf = 0,
        /// <summary>Condition decorator rule: non-zero means pass.</summary>
        Rule = 1,
        /// <summary>Utility selector score: returns the score.</summary>
        Score = 2,
    }

    public enum BtValueType : byte
    {
        Bool = 0,
        Int = 1,
        Float = 2,
        Float3 = 3,
        Handle = 4,
    }

    /// <summary>Reference to another agent or object of the adapter's world: an index plus a generation.</summary>
    [Serializable]
    public struct BtAgentHandle : IEquatable<BtAgentHandle>
    {
        public int Index;
        public int Generation;

        public BtAgentHandle(int index, int generation)
        {
            Index = index;
            Generation = generation;
        }

        public static BtAgentHandle Null => new BtAgentHandle(-1, 0);
        public bool IsNull => Index < 0 || Generation == 0;

        public bool Equals(BtAgentHandle other) => Index == other.Index && Generation == other.Generation;
        public override bool Equals(object obj) => obj is BtAgentHandle other && Equals(other);
        public override int GetHashCode() => (Index * 397) ^ Generation;
        public override string ToString() => IsNull ? "None" : $"#{Index}:{Generation}";
    }

    /// <summary>One 16-byte blackboard slot. The schema decides which view is valid.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    public struct BtSlot
    {
        [FieldOffset(0)] public int Int;
        [FieldOffset(0)] public float Float;
        [FieldOffset(0)] public float3 Float3;
        [FieldOffset(0)] public BtAgentHandle Handle;
        [FieldOffset(0)] public int4 Raw;
    }

    /// <summary>Flat preorder node. <see cref="End"/> is the index after the node's subtree.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BtNodeData
    {
        public BtNodeKind Kind;
        /// <summary>Scratch ints of the node's kernel (leaf and condition nodes).</summary>
        public byte Flags;
        public ushort ChildCount;
        public int End;
        public int Kernel;
        public int Scratch;
        public int ScoreStart;
        public int P0;
        public int P1;
        public int P2;
        public int P3;
    }

    /// <summary>Score kernel and parameters for one utility selector child.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BtScoreData
    {
        public int Kernel;
        public int Scratch;
        public int ScratchCount;
        public int P0;
        public int P1;
        public int P2;
        public int P3;
    }

    /// <summary>Per-agent PCG32 random stream, seeded from the actor id.</summary>
    [Serializable]
    public struct BtRandom
    {
        public ulong State;
        public ulong Increment;

        public static BtRandom FromSeed(ulong seed, ulong stream = 0x5851F42D4C957F2DUL)
        {
            var random = new BtRandom { State = 0, Increment = (stream << 1) | 1UL };
            random.NextUInt();
            random.State += seed;
            random.NextUInt();
            return random;
        }

        public uint NextUInt()
        {
            ulong old = State;
            State = old * 6364136223846793005UL + Increment;
            uint xorShifted = (uint)(((old >> 18) ^ old) >> 27);
            int rot = (int)(old >> 59);
            return (xorShifted >> rot) | (xorShifted << ((-rot) & 31));
        }

        /// <summary>Uniform float in [0, 1).</summary>
        public float NextFloat() => (NextUInt() >> 8) * (1f / 16777216f);

        /// <summary>Uniform int in [min, max). Returns min when the range is empty.</summary>
        public int NextInt(int min, int max)
        {
            if (max <= min)
                return min;
            return min + (int)(NextUInt() % (uint)(max - min));
        }
    }

    /// <summary>
    /// The shared time-slicing rule: an actor belongs to slice <c>hash(actorId) % N</c> and is evaluated in frames where
    /// <c>frame % N == slice</c>. Public so other schedulers (for example a crowd) use the identical rule.
    /// </summary>
    public static class BtTimeSlicing
    {
        /// <summary>Stable hash of an actor id; the same on every platform and run.</summary>
        public static uint Hash(ulong actorId)
        {
            return math.hash(new uint2((uint)actorId, (uint)(actorId >> 32)));
        }

        /// <summary>
        /// Stable 64-bit actor id from a string id (FNV-1a over UTF-16 code units). Use it everywhere a string actor id
        /// must feed the slice rule, so every system computes the same slice.
        /// </summary>
        public static ulong ActorId(string id)
        {
            ulong hash = 14695981039346656037UL;
            if (id == null)
                return hash;
            foreach (char c in id)
            {
                hash ^= c;
                hash *= 1099511628211UL;
            }

            return hash;
        }

        /// <summary>The slice of an actor for <paramref name="sliceCount"/> slices (slice = hash(actorId) % N).</summary>
        public static int SliceOf(ulong actorId, int sliceCount)
        {
            return sliceCount <= 1 ? 0 : (int)(Hash(actorId) % (uint)sliceCount);
        }

        /// <summary>True when a frame evaluates the given slice (frame % N == slice).</summary>
        public static bool IsSliceDue(long frameIndex, int slice, int sliceCount)
        {
            if (sliceCount <= 1)
                return true;
            long mod = frameIndex % sliceCount;
            if (mod < 0)
                mod += sliceCount;
            return mod == slice;
        }
    }
}
