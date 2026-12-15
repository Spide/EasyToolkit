using System.Diagnostics;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Easy.BehaviourTree.Jobs
{
    /// <summary>
    /// Signature of every kernel (leaf, rule and score). Kernels are static methods marked <c>[BurstCompile]</c> in a class
    /// marked <c>[BurstCompile]</c>; they only use blittable data reached through <see cref="BtLeafContext"/>.
    /// A leaf returns <c>(int)BtStatus</c>, a rule returns non-zero to pass, a score returns the score.
    /// </summary>
    public delegate int BtLeafFunction(ref BtLeafContext context);

    /// <summary>
    /// Everything a kernel may read or write for one agent during one tick. Valid only during the kernel call.
    /// </summary>
    public unsafe struct BtLeafContext
    {
        internal BtSlot* blackboard;
        internal int slotCount;
        internal int* scratch;
        internal int scratchCount;
        internal void* world;
        internal int worldSize;
        internal byte* intent;
        internal int intentSize;
        internal byte* events;
        internal int* eventCount;
        internal int eventSize;
        internal int eventCapacity;
        internal BtRandom* random;
        internal BtTraceSink* trace;
        internal int reasonCode;
        internal float4 reasonValues;

        /// <summary>Dense index of the agent in its world.</summary>
        public int AgentIndex;
        /// <summary>Stable actor id given when the agent was added.</summary>
        public ulong ActorId;
        /// <summary>Host time passed to <c>BtWorld.Schedule</c>.</summary>
        public double Time;
        /// <summary>
        /// Time since this agent's previous tick (host time). With time slicing this spans several frames. On the
        /// agent's first tick, and the first tick after a restore, it equals <see cref="FrameDeltaTime"/>. Never negative.
        /// </summary>
        public float DeltaTime;
        /// <summary>Frame delta passed to <c>BtWorld.Schedule</c>.</summary>
        public float FrameDeltaTime;
        /// <summary>Number of ticks this agent completed before the current one.</summary>
        public uint TickIndex;
        /// <summary>Flat index of the node being run (within its tree).</summary>
        public int NodeIndex;
        public int Param0;
        public int Param1;
        public int Param2;
        public int Param3;

        public int Param(int index)
        {
            switch (index)
            {
                case 0: return Param0;
                case 1: return Param1;
                case 2: return Param2;
                default: return Param3;
            }
        }

        public float ParamFloat(int index) => math.asfloat(Param(index));

        /// <summary>True when the agent is watched by the debugger; reasons and writes are traced only then.</summary>
        public bool IsWatched => trace != null;

        // Blackboard ---------------------------------------------------------------------------

        public BtSlot GetSlot(int slot)
        {
            CheckSlot(slot);
            return blackboard[slot];
        }

        public bool GetBool(int slot) => GetSlot(slot).Int != 0;
        public int GetInt(int slot) => GetSlot(slot).Int;
        public float GetFloat(int slot) => GetSlot(slot).Float;
        public float3 GetFloat3(int slot) => GetSlot(slot).Float3;
        public BtAgentHandle GetHandle(int slot) => GetSlot(slot).Handle;

        public void SetSlot(int slot, BtSlot value)
        {
            CheckSlot(slot);
            BtSlot* target = blackboard + slot;
            if (trace != null && !math.all(target->Raw == value.Raw))
                trace->WriteBlackboard(slot, value);
            *target = value;
        }

        public void SetBool(int slot, bool value) => SetSlot(slot, new BtSlot { Raw = new int4(value ? 1 : 0, 0, 0, 0) });
        public void SetInt(int slot, int value) => SetSlot(slot, new BtSlot { Raw = new int4(value, 0, 0, 0) });
        public void SetFloat(int slot, float value) => SetSlot(slot, new BtSlot { Raw = new int4(math.asint(value), 0, 0, 0) });
        public void SetFloat3(int slot, float3 value) => SetSlot(slot, new BtSlot { Raw = new int4(math.asint(value), 0) });
        public void SetHandle(int slot, BtAgentHandle value) => SetSlot(slot, new BtSlot { Raw = new int4(value.Index, value.Generation, 0, 0) });

        // Node scratch (per agent, per node; declared by the kernel registration) ---------------

        public int ScratchCount => scratchCount;

        public int GetScratch(int index)
        {
            CheckScratch(index);
            return scratch[index];
        }

        public void SetScratch(int index, int value)
        {
            CheckScratch(index);
            scratch[index] = value;
        }

        public float GetScratchFloat(int index) => math.asfloat(GetScratch(index));
        public void SetScratchFloat(int index, float value) => SetScratch(index, math.asint(value));

        // Adapter data ----------------------------------------------------------------------------

        /// <summary>The adapter's world snapshot struct given to <c>BtWorld.SetWorldData</c>. Treat as read-only.</summary>
        public ref T World<T>() where T : unmanaged
        {
            CheckSize(UnsafeUtility.SizeOf<T>(), worldSize);
            return ref UnsafeUtility.AsRef<T>(world);
        }

        /// <summary>This agent's intent slot (latest wins), read by the adapter after the job completes.</summary>
        public ref T Intent<T>() where T : unmanaged
        {
            CheckSize(UnsafeUtility.SizeOf<T>(), intentSize);
            return ref UnsafeUtility.AsRef<T>(intent);
        }

        /// <summary>Appends a one-shot event; returns false when this tick's event slots are full.</summary>
        public bool Emit<T>(T value) where T : unmanaged
        {
            CheckSize(UnsafeUtility.SizeOf<T>(), eventSize);
            int count = *eventCount;
            if (count >= eventCapacity)
                return false;

            UnsafeUtility.MemClear(events + count * eventSize, eventSize);
            UnsafeUtility.CopyStructureToPtr(ref value, events + count * eventSize);
            *eventCount = count + 1;
            if (trace != null)
                trace->WriteEvent(count);
            return true;
        }

        public ref BtRandom Random => ref UnsafeUtility.AsRef<BtRandom>(random);

        // Debugging ------------------------------------------------------------------------------

        /// <summary>
        /// Records why the current node returned its result. Codes and texts come from the kernel registration.
        /// Cheap when the agent is not watched.
        /// </summary>
        public void Explain(int code, float a = 0f, float b = 0f, float c = 0f, float d = 0f)
        {
            if (trace == null)
                return;
            reasonCode = code;
            reasonValues = new float4(a, b, c, d);
        }

        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        private void CheckSlot(int slot)
        {
            if ((uint)slot >= (uint)slotCount)
                throw new System.IndexOutOfRangeException("Blackboard slot is out of range for this tree.");
        }

        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        private void CheckScratch(int index)
        {
            if ((uint)index >= (uint)scratchCount)
                throw new System.IndexOutOfRangeException("Scratch index is out of range; declare scratch when registering the kernel.");
        }

        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        private static void CheckSize(int size, int available)
        {
            if (size > available)
                throw new System.ArgumentException("Struct is larger than the space configured in BtWorldSettings.");
        }
    }
}
