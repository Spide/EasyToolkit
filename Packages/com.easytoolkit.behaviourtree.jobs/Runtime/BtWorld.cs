using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Easy.BehaviourTree.Jobs
{
    [Serializable]
    public struct BtWorldSettings
    {
        /// <summary>Maximum number of agents.</summary>
        public int Capacity;
        /// <summary>Blackboard slots per agent; every registered tree's schema must fit.</summary>
        public int MaxBlackboardSlots;
        /// <summary>Scratch ints per agent; every registered tree's scratch must fit.</summary>
        public int MaxScratch;
        /// <summary>Bytes of the per-agent intent slot (see <see cref="BtLeafContext.Intent{T}"/>).</summary>
        public int IntentSize;
        /// <summary>Bytes of one event (see <see cref="BtLeafContext.Emit{T}"/>).</summary>
        public int EventSize;
        /// <summary>Events one agent may emit per tick.</summary>
        public int EventsPerTick;
        /// <summary>Agents evaluated per frame at most; the rest carry over round-robin. 0 = no cap.</summary>
        public int MaxTicksPerFrame;
        /// <summary>Agents that can be watched at once.</summary>
        public int MaxWatched;
        /// <summary>Ticks kept in a watched agent's history ring.</summary>
        public int TraceTicks;
        /// <summary>Records kept in a watched agent's record ring.</summary>
        public int TraceRecords;
        public BtTimeoutClock TimeoutClock;
        /// <summary>Inner loop batch count of the interpreter job.</summary>
        public int BatchSize;

        public static BtWorldSettings Default => new BtWorldSettings
        {
            Capacity = 1024,
            MaxBlackboardSlots = 16,
            MaxScratch = 16,
            IntentSize = 64,
            EventSize = 16,
            EventsPerTick = 4,
            MaxTicksPerFrame = 0,
            MaxWatched = 4,
            TraceTicks = 256,
            TraceRecords = 8192,
            TimeoutClock = BtTimeoutClock.FrameDelta,
            BatchSize = 8,
        };
    }

    /// <summary>Plain-struct copy of one agent's state for migration and save (state, scratch, blackboard, RNG, intent).</summary>
    [Serializable]
    public sealed class BtAgentSnapshot
    {
        public BtAgentState State;
        public BtSlot[] Blackboard = Array.Empty<BtSlot>();
        public int[] Scratch = Array.Empty<int>();
        public byte[] Intent = Array.Empty<byte>();
    }

    /// <summary>
    /// A set of agents evaluated by the Jobs and Burst interpreter. Main-thread API: add agents, push blackboard
    /// values, <see cref="Schedule"/> once per frame, <see cref="Complete"/> (for example at the start of the next frame),
    /// then read intents, events and statuses. Not a singleton; create one per runtime and dispose it.
    /// </summary>
    public sealed class BtWorld : IDisposable
    {
        private readonly BtLeafRegistry registry;
        private readonly BtWorldSettings settings;
        private readonly List<BtCompiledTree> trees = new List<BtCompiledTree>();
        private readonly Stack<int> freeIndices = new Stack<int>();
        private readonly Dictionary<int, Breakpoint> breakpoints = new Dictionary<int, Breakpoint>();
        private readonly int[] watchedAgents;

        private NativeArray<BtTreeHeader> treeHeaders;
        private NativeArray<BtNodeData> nodes;
        private NativeArray<BtScoreData> scores;
        private NativeArray<int> scratchInit;
        private NativeArray<BtAgentState> states;
        private NativeArray<BtSlot> blackboard;
        private NativeArray<int> scratch;
        private NativeArray<byte> intents;
        private NativeArray<byte> events;
        private NativeArray<int> due;
        private NativeArray<int> control;
        private NativeArray<BtWatchHeader> watchHeaders;
        private NativeArray<BtTraceRecord> traceRecords;
        private NativeArray<BtTraceTick> traceTicks;
        private NativeArray<byte> worldData;
        private int worldDataSize;
        private int highWater;
        private JobHandle pending;
        private bool scheduled;
        private bool disposed;

        public BtWorld(BtLeafRegistry registry, BtWorldSettings settings)
        {
            this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
            if (settings.Capacity <= 0) throw new ArgumentOutOfRangeException(nameof(settings), "Capacity must be positive.");
            settings.MaxBlackboardSlots = Math.Max(1, settings.MaxBlackboardSlots);
            settings.MaxScratch = Math.Max(1, settings.MaxScratch);
            settings.IntentSize = Math.Max(1, settings.IntentSize);
            settings.EventSize = Math.Max(1, settings.EventSize);
            settings.EventsPerTick = Math.Max(0, settings.EventsPerTick);
            settings.MaxWatched = Math.Max(0, settings.MaxWatched);
            settings.TraceTicks = Math.Max(1, settings.TraceTicks);
            settings.TraceRecords = Math.Max(16, settings.TraceRecords);
            settings.BatchSize = Math.Max(1, settings.BatchSize);
            this.settings = settings;

            int capacity = settings.Capacity;
            states = new NativeArray<BtAgentState>(capacity, Allocator.Persistent);
            blackboard = new NativeArray<BtSlot>(capacity * settings.MaxBlackboardSlots, Allocator.Persistent);
            scratch = new NativeArray<int>(capacity * settings.MaxScratch, Allocator.Persistent);
            intents = new NativeArray<byte>(capacity * settings.IntentSize, Allocator.Persistent);
            events = new NativeArray<byte>(Math.Max(1, capacity * settings.EventSize * settings.EventsPerTick), Allocator.Persistent);
            due = new NativeArray<int>(capacity, Allocator.Persistent);
            control = new NativeArray<int>(2, Allocator.Persistent);
            int watched = Math.Max(1, settings.MaxWatched);
            watchHeaders = new NativeArray<BtWatchHeader>(watched, Allocator.Persistent);
            traceRecords = new NativeArray<BtTraceRecord>(watched * settings.TraceRecords, Allocator.Persistent);
            traceTicks = new NativeArray<BtTraceTick>(watched * settings.TraceTicks, Allocator.Persistent);
            worldData = new NativeArray<byte>(16, Allocator.Persistent);
            watchedAgents = new int[settings.MaxWatched];
            for (int i = 0; i < watchedAgents.Length; i++)
                watchedAgents[i] = -1;
            treeHeaders = new NativeArray<BtTreeHeader>(1, Allocator.Persistent);
            nodes = new NativeArray<BtNodeData>(1, Allocator.Persistent);
            scores = new NativeArray<BtScoreData>(1, Allocator.Persistent);
            scratchInit = new NativeArray<int>(1, Allocator.Persistent);
        }

        public BtLeafRegistry Registry => registry;
        public BtWorldSettings Settings => settings;
        public IReadOnlyList<BtCompiledTree> Trees => trees;
        public int Capacity => settings.Capacity;
        public int Count { get; private set; }
        /// <summary>Incremented by every <see cref="Schedule"/>; drives the slice rule.</summary>
        public long FrameIndex { get; private set; }
        /// <summary>Agents evaluated by the latest scheduled frame.</summary>
        public int LastTickCount { get; private set; }
        public bool IsScheduled => scheduled;
        public bool IsDisposed => disposed;

        /// <summary>Raised on the main thread after <see cref="Complete"/> when a breakpoint put an agent on hold.</summary>
        public event Action<BtAgentHandle, int> BreakpointHit;

        // Trees ---------------------------------------------------------------------------------------

        /// <summary>Copies a compiled tree into the world and returns its tree index.</summary>
        public int RegisterTree(BtCompiledTree tree)
        {
            EnsureIdle();
            if (tree == null || !tree.IsCreated) throw new ArgumentException("Tree is null or disposed.", nameof(tree));
            if (tree.Registry != registry) throw new ArgumentException("Tree was compiled against a different registry.", nameof(tree));
            if (tree.SlotCount > settings.MaxBlackboardSlots)
                throw new ArgumentException($"Tree '{tree.Name}' needs {tree.SlotCount} blackboard slots; the world allows {settings.MaxBlackboardSlots}.");
            if (tree.ScratchSize > settings.MaxScratch)
                throw new ArgumentException($"Tree '{tree.Name}' needs {tree.ScratchSize} scratch ints; the world allows {settings.MaxScratch}.");

            int index = trees.IndexOf(tree);
            if (index >= 0)
                return index;

            trees.Add(tree);
            RebuildTreeTables();
            return trees.Count - 1;
        }

        private void RebuildTreeTables()
        {
            int nodeCount = 0, scoreCount = 0, scratchCount = 0;
            foreach (var tree in trees)
            {
                nodeCount += tree.NodeCount;
                scoreCount += tree.ScoreCount;
                scratchCount += tree.ScratchSize;
            }

            Replace(ref treeHeaders, Math.Max(1, trees.Count));
            Replace(ref nodes, Math.Max(1, nodeCount));
            Replace(ref scores, Math.Max(1, scoreCount));
            Replace(ref scratchInit, Math.Max(1, scratchCount));

            int nodeOffset = 0, scoreOffset = 0, scratchOffset = 0;
            for (int t = 0; t < trees.Count; t++)
            {
                var tree = trees[t];
                NativeArray<BtNodeData>.Copy(tree.Nodes, 0, nodes, nodeOffset, tree.NodeCount);
                if (tree.ScoreCount > 0)
                    NativeArray<BtScoreData>.Copy(tree.Scores, 0, scores, scoreOffset, tree.ScoreCount);
                if (tree.ScratchSize > 0)
                    NativeArray<int>.Copy(tree.ScratchInit, 0, scratchInit, scratchOffset, tree.ScratchSize);
                treeHeaders[t] = new BtTreeHeader
                {
                    NodeOffset = nodeOffset,
                    NodeCount = tree.NodeCount,
                    ScoreOffset = scoreOffset,
                    ScratchInitOffset = scratchOffset,
                    ScratchSize = tree.ScratchSize,
                    SlotCount = tree.SlotCount,
                };
                nodeOffset += tree.NodeCount;
                scoreOffset += tree.ScoreCount;
                scratchOffset += tree.ScratchSize;
            }
        }

        private static void Replace<T>(ref NativeArray<T> array, int length) where T : struct
        {
            if (array.IsCreated)
                array.Dispose();
            array = new NativeArray<T>(length, Allocator.Persistent);
        }

        // Agents --------------------------------------------------------------------------------------

        /// <summary>Adds an agent running <paramref name="treeIndex"/>; blackboard starts zeroed, RNG seeded from the actor id.</summary>
        public BtAgentHandle Add(int treeIndex, ulong actorId, int sliceCount = 1)
        {
            EnsureIdle();
            if ((uint)treeIndex >= (uint)trees.Count) throw new ArgumentOutOfRangeException(nameof(treeIndex));

            int index;
            if (freeIndices.Count > 0)
                index = freeIndices.Pop();
            else if (highWater < settings.Capacity)
                index = highWater++;
            else
                throw new InvalidOperationException($"BtWorld is full ({settings.Capacity} agents).");

            var state = states[index];
            int generation = state.Generation + 1;
            if (generation <= 0) generation = 1;
            sliceCount = Math.Max(1, sliceCount);
            state = new BtAgentState
            {
                ActorId = actorId,
                Random = BtRandom.FromSeed(actorId),
                Tree = treeIndex,
                Generation = generation,
                SliceCount = sliceCount,
                Slice = BtTimeSlicing.SliceOf(actorId, sliceCount),
                WatchSlot = -1,
                LastStatus = BtStatus.Failed,
                Flags = BtAgentFlags.Alive | BtAgentFlags.Active,
            };
            states[index] = state;
            ClearAgentData(index);
            ResetScratch(index);
            Count++;
            return new BtAgentHandle(index, generation);
        }

        public void Remove(BtAgentHandle agent)
        {
            EnsureIdle();
            int index = Resolve(agent);
            Unwatch(agent);
            breakpoints.Remove(index);
            var state = states[index];
            state.Flags = 0;
            states[index] = state;
            ClearAgentData(index);
            freeIndices.Push(index);
            Count--;
        }

        public bool IsValid(BtAgentHandle agent)
        {
            if ((uint)agent.Index >= (uint)settings.Capacity)
                return false;
            var state = states[agent.Index];
            return (state.Flags & BtAgentFlags.Alive) != 0 && state.Generation == agent.Generation;
        }

        public BtAgentHandle HandleAt(int index)
        {
            if ((uint)index >= (uint)settings.Capacity) return BtAgentHandle.Null;
            var state = states[index];
            return (state.Flags & BtAgentFlags.Alive) != 0 ? new BtAgentHandle(index, state.Generation) : BtAgentHandle.Null;
        }

        public BtAgentState GetState(BtAgentHandle agent) => states[Resolve(agent)];
        public BtCompiledTree TreeOf(BtAgentHandle agent) => trees[states[Resolve(agent)].Tree];
        public ulong ActorIdOf(BtAgentHandle agent) => states[Resolve(agent)].ActorId;

        /// <summary>Off and Dormant agents are inactive: never ticked, state kept.</summary>
        public void SetActive(BtAgentHandle agent, bool active) => SetFlag(agent, BtAgentFlags.Active, active);
        public bool IsActive(BtAgentHandle agent) => HasFlag(agent, BtAgentFlags.Active);

        /// <summary>Sets N of the slice rule (slice = hash(actorId) % N); the sim LOD tier decides N.</summary>
        public void SetSliceCount(BtAgentHandle agent, int sliceCount)
        {
            EnsureIdle();
            int index = Resolve(agent);
            var state = states[index];
            state.SliceCount = Math.Max(1, sliceCount);
            state.Slice = BtTimeSlicing.SliceOf(state.ActorId, state.SliceCount);
            states[index] = state;
        }

        /// <summary>Event wake: the agent ticks in the next scheduled frame whatever its slice.</summary>
        public void Wake(BtAgentHandle agent) => SetFlag(agent, BtAgentFlags.Woken, true);

        /// <summary>Same as the managed <c>Stop()</c> on the root: resets Repeat and Timeout state along the decorator chain.</summary>
        public void Stop(BtAgentHandle agent)
        {
            EnsureIdle();
            int index = Resolve(agent);
            var state = states[index];
            var tree = trees[state.Tree];
            var header = treeHeaders[state.Tree];
            int node = 0;
            while (node < tree.NodeCount)
            {
                var data = tree.Nodes[node];
                if (data.Kind == BtNodeKind.Repeat || data.Kind == BtNodeKind.Timeout)
                    scratch[index * settings.MaxScratch + data.Scratch] = scratchInit[header.ScratchInitOffset + data.Scratch];
                else if (data.Kind != BtNodeKind.Note)
                    break;
                node++;
            }
        }

        /// <summary>Resets every node scratch value (Repeat counters, Timeout timers, kernel scratch) to its initial value.</summary>
        public void ResetScratch(BtAgentHandle agent)
        {
            EnsureIdle();
            ResetScratch(Resolve(agent));
        }

        public bool WasTicked(BtAgentHandle agent) => HasFlag(agent, BtAgentFlags.Ticked);
        public BtStatus LastStatus(BtAgentHandle agent) => states[Resolve(agent)].LastStatus;
        public uint TickCount(BtAgentHandle agent) => states[Resolve(agent)].TickCount;

        // Blackboard, intents, events, world data -------------------------------------------------------

        public BtSlot GetSlot(BtAgentHandle agent, int slot) => blackboard[SlotIndex(agent, slot)];

        public void SetSlot(BtAgentHandle agent, int slot, BtSlot value)
        {
            EnsureIdle();
            blackboard[SlotIndex(agent, slot)] = value;
        }

        public bool GetBool(BtAgentHandle agent, int slot) => GetSlot(agent, slot).Int != 0;
        public int GetInt(BtAgentHandle agent, int slot) => GetSlot(agent, slot).Int;
        public float GetFloat(BtAgentHandle agent, int slot) => GetSlot(agent, slot).Float;
        public float3 GetFloat3(BtAgentHandle agent, int slot) => GetSlot(agent, slot).Float3;
        public BtAgentHandle GetHandle(BtAgentHandle agent, int slot) => GetSlot(agent, slot).Handle;
        public void SetBool(BtAgentHandle agent, int slot, bool value) => SetSlot(agent, slot, new BtSlot { Raw = new int4(value ? 1 : 0, 0, 0, 0) });
        public void SetInt(BtAgentHandle agent, int slot, int value) => SetSlot(agent, slot, new BtSlot { Raw = new int4(value, 0, 0, 0) });
        public void SetFloat(BtAgentHandle agent, int slot, float value) => SetSlot(agent, slot, new BtSlot { Raw = new int4(math.asint(value), 0, 0, 0) });
        public void SetFloat3(BtAgentHandle agent, int slot, float3 value) => SetSlot(agent, slot, new BtSlot { Raw = new int4(math.asint(value), 0) });
        public void SetHandle(BtAgentHandle agent, int slot, BtAgentHandle value) => SetSlot(agent, slot, new BtSlot { Raw = new int4(value.Index, value.Generation, 0, 0) });

        /// <summary>
        /// Copies the adapter's unmanaged world struct (usually raw pointers to its snapshot arrays) for the next ticks.
        /// The job safety system cannot see memory behind those pointers: the adapter must keep it allocated and must not
        /// write, resize or reallocate it between <see cref="Schedule"/> and <see cref="Complete"/>. Main thread only.
        /// </summary>
        public unsafe void SetWorldData<T>(in T data) where T : unmanaged
        {
            EnsureIdle();
            int size = UnsafeUtility.SizeOf<T>();
            if (size > worldData.Length)
                Replace(ref worldData, size);
            T copy = data;
            UnsafeUtility.CopyStructureToPtr(ref copy, worldData.GetUnsafePtr());
            worldDataSize = size;
        }

        public unsafe ref T Intent<T>(BtAgentHandle agent) where T : unmanaged
        {
            EnsureIdle();
            int index = Resolve(agent);
            if (UnsafeUtility.SizeOf<T>() > settings.IntentSize)
                throw new ArgumentException("Intent type is larger than BtWorldSettings.IntentSize.");
            return ref UnsafeUtility.AsRef<T>((byte*)intents.GetUnsafePtr() + (long)index * settings.IntentSize);
        }

        public int EventCount(BtAgentHandle agent) => states[Resolve(agent)].EventCount;

        public unsafe T Event<T>(BtAgentHandle agent, int eventIndex) where T : unmanaged
        {
            EnsureIdle();
            int index = Resolve(agent);
            if ((uint)eventIndex >= (uint)states[index].EventCount) throw new ArgumentOutOfRangeException(nameof(eventIndex));
            if (UnsafeUtility.SizeOf<T>() > settings.EventSize) throw new ArgumentException("Event type is larger than BtWorldSettings.EventSize.");
            byte* source = (byte*)events.GetUnsafeReadOnlyPtr() + ((long)index * settings.EventsPerTick + eventIndex) * settings.EventSize;
            UnsafeUtility.CopyPtrToStructure(source, out T value);
            return value;
        }

        // Ticking ---------------------------------------------------------------------------------------

        /// <summary>
        /// Builds the due list on the main thread (Burst) and schedules the interpreter. Call <see cref="Complete"/>
        /// before touching the world again. <see cref="Schedule"/>, <see cref="Complete"/> and every other BtWorld member
        /// are main-thread only; the world data given to <see cref="SetWorldData{T}"/> must stay valid and unchanged
        /// until <see cref="Complete"/> returns.
        /// </summary>
        public unsafe JobHandle Schedule(double time, float deltaTime, JobHandle dependsOn = default)
        {
            EnsureIdle();
            FrameIndex++;
            var dueJob = new BtDueListJob
            {
                States = states,
                Due = due,
                Control = control,
                Capacity = highWater,
                FrameIndex = FrameIndex,
                MaxTicks = settings.MaxTicksPerFrame > 0 ? settings.MaxTicksPerFrame : settings.Capacity,
            };
            dueJob.Run();
            int dueCount = control[0];
            LastTickCount = dueCount;

            var tickJob = new BtTickJob
            {
                Due = due,
                Trees = treeHeaders,
                Nodes = nodes,
                Scores = scores,
                Kernels = registry.GetPointers(),
                States = states,
                Blackboard = blackboard,
                Scratch = scratch,
                Intents = intents,
                Events = events,
                WatchHeaders = watchHeaders,
                TraceRecords = traceRecords,
                TraceTicks = traceTicks,
                WorldData = worldDataSize > 0 ? worldData.GetUnsafePtr() : null,
                WorldSize = worldDataSize,
                SlotStride = settings.MaxBlackboardSlots,
                ScratchStride = settings.MaxScratch,
                IntentSize = settings.IntentSize,
                EventSize = settings.EventSize,
                EventsPerTick = settings.EventsPerTick,
                RecordCapacity = settings.TraceRecords,
                TickCapacity = settings.TraceTicks,
                Time = time,
                DeltaTime = deltaTime,
                TimeoutClock = settings.TimeoutClock,
            };
            pending = tickJob.Schedule(dueCount, settings.BatchSize, dependsOn);
            scheduled = true;
            return pending;
        }

        /// <summary>Completes the scheduled tick and evaluates breakpoints of watched agents.</summary>
        public void Complete()
        {
            if (!scheduled)
                return;
            pending.Complete();
            scheduled = false;
            if (breakpoints.Count > 0)
                CheckBreakpoints();
        }

        /// <summary>Schedule and complete in one call (tests, tools, synchronous use).</summary>
        public void Tick(double time, float deltaTime)
        {
            Schedule(time, deltaTime);
            Complete();
        }

        // Debugging: watch, trace, hold, step, breakpoints ----------------------------------------------

        public bool IsWatched(BtAgentHandle agent) => states[Resolve(agent)].WatchSlot >= 0;

        /// <summary>Starts writing the agent's trace ring. Returns false when all watch slots are taken.</summary>
        public bool Watch(BtAgentHandle agent)
        {
            EnsureIdle();
            int index = Resolve(agent);
            var state = states[index];
            if (state.WatchSlot >= 0)
                return true;

            for (int slot = 0; slot < watchedAgents.Length; slot++)
            {
                if (watchedAgents[slot] >= 0)
                    continue;

                watchedAgents[slot] = index;
                watchHeaders[slot] = new BtWatchHeader { Agent = index, Generation = state.Generation };
                state.WatchSlot = (short)slot;
                states[index] = state;
                return true;
            }

            return false;
        }

        public void Unwatch(BtAgentHandle agent)
        {
            EnsureIdle();
            int index = Resolve(agent);
            var state = states[index];
            if (state.WatchSlot < 0)
                return;
            watchedAgents[state.WatchSlot] = -1;
            state.WatchSlot = -1;
            states[index] = state;
        }

        /// <summary>Number of traced ticks available (at most <see cref="BtWorldSettings.TraceTicks"/>).</summary>
        public int TraceTickCount(BtAgentHandle agent)
        {
            int slot = WatchSlotOf(agent);
            if (slot < 0) return 0;
            var header = watchHeaders[slot];
            int count = Math.Min(header.TicksWritten, settings.TraceTicks);
            // Drop ticks whose records were overwritten by the record ring.
            while (count > 0)
            {
                var oldest = traceTicks[slot * settings.TraceTicks + (header.TicksWritten - count) % settings.TraceTicks];
                if (header.RecordsWritten - oldest.FirstRecord <= settings.TraceRecords)
                    break;
                count--;
            }
            return count;
        }

        /// <summary>Reads one traced tick; <paramref name="back"/> 0 is the latest.</summary>
        public bool TryGetTraceTick(BtAgentHandle agent, int back, out BtTraceTick tick, List<BtTraceRecord> records)
        {
            EnsureIdle();
            tick = default;
            records?.Clear();
            int slot = WatchSlotOf(agent);
            if (slot < 0 || back < 0 || back >= TraceTickCount(agent))
                return false;

            var header = watchHeaders[slot];
            tick = traceTicks[slot * settings.TraceTicks + (header.TicksWritten - 1 - back) % settings.TraceTicks];
            if (records != null)
            {
                for (int i = 0; i < tick.RecordCount; i++)
                    records.Add(traceRecords[slot * settings.TraceRecords + (tick.FirstRecord + i) % settings.TraceRecords]);
            }

            return true;
        }

        /// <summary>Hold: the agent stops ticking until <see cref="Step"/> or <see cref="SetHold"/>(false).</summary>
        public void SetHold(BtAgentHandle agent, bool hold) => SetFlag(agent, BtAgentFlags.Hold, hold);
        public bool IsHeld(BtAgentHandle agent) => HasFlag(agent, BtAgentFlags.Hold);

        /// <summary>A held agent ticks once in the next scheduled frame.</summary>
        public void Step(BtAgentHandle agent) => SetFlag(agent, BtAgentFlags.Step, true);

        /// <summary>Holds a watched agent after a tick in which <paramref name="node"/> finished with <paramref name="status"/>.</summary>
        public void SetBreakpoint(BtAgentHandle agent, int node, BtStatus status)
        {
            breakpoints[Resolve(agent)] = new Breakpoint { Node = node, Status = status, Generation = agent.Generation };
        }

        public void ClearBreakpoint(BtAgentHandle agent)
        {
            breakpoints.Remove(Resolve(agent));
        }

        public bool TryGetBreakpoint(BtAgentHandle agent, out int node, out BtStatus status)
        {
            if (breakpoints.TryGetValue(Resolve(agent), out var breakpoint))
            {
                node = breakpoint.Node;
                status = breakpoint.Status;
                return true;
            }

            node = -1;
            status = default;
            return false;
        }

        private readonly List<int> breakpointScratch = new List<int>();
        private readonly List<BtTraceRecord> breakpointRecords = new List<BtTraceRecord>();

        private void CheckBreakpoints()
        {
            breakpointScratch.Clear();
            breakpointScratch.AddRange(breakpoints.Keys);
            foreach (int index in breakpointScratch)
            {
                var breakpoint = breakpoints[index];
                var handle = new BtAgentHandle(index, breakpoint.Generation);
                if (!IsValid(handle) || !WasTicked(handle) || !IsWatched(handle))
                    continue;
                if (!TryGetTraceTick(handle, 0, out _, breakpointRecords))
                    continue;

                foreach (var record in breakpointRecords)
                {
                    if (record.Kind == BtTraceKind.Node && record.Index == breakpoint.Node && record.Status == breakpoint.Status)
                    {
                        SetHold(handle, true);
                        BreakpointHit?.Invoke(handle, breakpoint.Node);
                        break;
                    }
                }
            }
        }

        // Capture and restore ------------------------------------------------------------------------------

        public BtAgentSnapshot Capture(BtAgentHandle agent, BtAgentSnapshot into = null)
        {
            EnsureIdle();
            int index = Resolve(agent);
            into ??= new BtAgentSnapshot();
            into.State = states[index];
            into.State.WatchSlot = -1;
            into.Blackboard = Slice(blackboard, index * settings.MaxBlackboardSlots, settings.MaxBlackboardSlots, into.Blackboard);
            into.Scratch = Slice(scratch, index * settings.MaxScratch, settings.MaxScratch, into.Scratch);
            into.Intent = Slice(intents, index * settings.IntentSize, settings.IntentSize, into.Intent);
            return into;
        }

        /// <summary>
        /// Restores a captured agent into an existing agent of the same tree: actor id, slice, RNG, tick count, pending
        /// wake and cap carry-over flags, active flag, all node scratch (Repeat, Timeout, kernel scratch), blackboard and
        /// intent, so the agent is due and decides the same way. The handle, watch slot, hold and step stay those of the
        /// target agent. Composites (Sequence, Selector, Parallel, Utility) keep no state between ticks. The last tick
        /// time is not restored (it may be another host's clock): the first tick after a restore uses the frame delta.
        /// </summary>
        public void Restore(BtAgentHandle agent, BtAgentSnapshot snapshot)
        {
            EnsureIdle();
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            int index = Resolve(agent);
            var current = states[index];
            if (snapshot.State.Tree != current.Tree)
                throw new ArgumentException("Snapshot was captured from an agent of another tree.");

            var restored = snapshot.State;
            restored.Generation = current.Generation;
            restored.WatchSlot = current.WatchSlot;
            // The captured LastTickTime may come from another host's clock (migration): forget it, so the first tick
            // after a restore uses the frame delta as DeltaTime.
            restored.Flags = (restored.Flags & ~(BtAgentFlags.Hold | BtAgentFlags.Step | BtAgentFlags.HasTicked)) | BtAgentFlags.Alive
                | (current.Flags & (BtAgentFlags.Hold | BtAgentFlags.Step));
            restored.LastTickTime = 0;
            states[index] = restored;
            CopyInto(snapshot.Blackboard, blackboard, index * settings.MaxBlackboardSlots, settings.MaxBlackboardSlots);
            CopyInto(snapshot.Scratch, scratch, index * settings.MaxScratch, settings.MaxScratch);
            CopyInto(snapshot.Intent, intents, index * settings.IntentSize, settings.IntentSize);
        }

        private static T[] Slice<T>(NativeArray<T> source, int start, int length, T[] buffer) where T : struct
        {
            if (buffer == null || buffer.Length != length)
                buffer = new T[length];
            NativeArray<T>.Copy(source, start, buffer, 0, length);
            return buffer;
        }

        private static void CopyInto<T>(T[] source, NativeArray<T> target, int start, int length) where T : struct
        {
            if (source == null)
                return;
            NativeArray<T>.Copy(source, 0, target, start, Math.Min(length, source.Length));
        }

        // Internals -------------------------------------------------------------------------------------

        private int WatchSlotOf(BtAgentHandle agent)
        {
            if (!IsValid(agent)) return -1;
            return states[agent.Index].WatchSlot;
        }

        private int SlotIndex(BtAgentHandle agent, int slot)
        {
            int index = Resolve(agent);
            if ((uint)slot >= (uint)trees[states[index].Tree].SlotCount)
                throw new ArgumentOutOfRangeException(nameof(slot));
            return index * settings.MaxBlackboardSlots + slot;
        }

        private void ClearAgentData(int index)
        {
            for (int i = 0; i < settings.MaxBlackboardSlots; i++)
                blackboard[index * settings.MaxBlackboardSlots + i] = default;
            for (int i = 0; i < settings.IntentSize; i++)
                intents[index * settings.IntentSize + i] = 0;
        }

        private void ResetScratch(int index)
        {
            var header = treeHeaders[states[index].Tree];
            for (int i = 0; i < settings.MaxScratch; i++)
                scratch[index * settings.MaxScratch + i] = i < header.ScratchSize ? scratchInit[header.ScratchInitOffset + i] : 0;
        }

        private void SetFlag(BtAgentHandle agent, BtAgentFlags flag, bool value)
        {
            EnsureIdle();
            int index = Resolve(agent);
            var state = states[index];
            if (value) state.Flags |= flag;
            else state.Flags &= ~flag;
            states[index] = state;
        }

        private bool HasFlag(BtAgentHandle agent, BtAgentFlags flag) => (states[Resolve(agent)].Flags & flag) != 0;

        private int Resolve(BtAgentHandle agent)
        {
            if (disposed) throw new ObjectDisposedException(nameof(BtWorld));
            if (!IsValid(agent)) throw new ArgumentException($"Agent handle {agent} is not valid in this world.", nameof(agent));
            return agent.Index;
        }

        private void EnsureIdle()
        {
            if (disposed) throw new ObjectDisposedException(nameof(BtWorld));
            if (scheduled) throw new InvalidOperationException("A BtWorld tick is scheduled; call Complete() first.");
        }

        public void Dispose()
        {
            if (disposed) return;
            if (scheduled) pending.Complete();
            scheduled = false;
            disposed = true;
            DisposeArray(ref treeHeaders);
            DisposeArray(ref nodes);
            DisposeArray(ref scores);
            DisposeArray(ref scratchInit);
            DisposeArray(ref states);
            DisposeArray(ref blackboard);
            DisposeArray(ref scratch);
            DisposeArray(ref intents);
            DisposeArray(ref events);
            DisposeArray(ref due);
            DisposeArray(ref control);
            DisposeArray(ref watchHeaders);
            DisposeArray(ref traceRecords);
            DisposeArray(ref traceTicks);
            DisposeArray(ref worldData);
        }

        private static void DisposeArray<T>(ref NativeArray<T> array) where T : struct
        {
            if (array.IsCreated) array.Dispose();
        }

        private struct Breakpoint
        {
            public int Node;
            public BtStatus Status;
            public int Generation;
        }
    }
}
