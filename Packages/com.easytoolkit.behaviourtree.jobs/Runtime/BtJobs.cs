using System.Runtime.InteropServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace Easy.BehaviourTree.Jobs
{
    /// <summary>How <see cref="BtNodeKind.Timeout"/> measures time.</summary>
    public enum BtTimeoutClock : byte
    {
        /// <summary>
        /// Subtract the frame delta passed to Schedule once per tick, exactly like the managed <c>TimeoutDecorator</c>
        /// (Time.deltaTime per Run). Identical results to the managed runtime, but a sliced agent's timer runs slow.
        /// </summary>
        FrameDelta = 0,
        /// <summary>
        /// Subtract the real time since the agent's previous tick (<see cref="BtLeafContext.DeltaTime"/>). Correct
        /// elapsed time for sliced agents; diverges from the managed runtime whenever the agent does not tick every frame.
        /// </summary>
        SinceLastTick = 1,
    }

    [System.Flags]
    internal enum BtAgentFlags : byte
    {
        Alive = 1,
        Active = 2,
        Woken = 4,
        Pending = 8,
        Hold = 16,
        Step = 32,
        Ticked = 64,
        HasTicked = 128,
    }

    /// <summary>Per-agent runtime state: plain data, so it can be captured and restored.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BtAgentState
    {
        public ulong ActorId;
        public BtRandom Random;
        public double LastTickTime;
        public int Tree;
        public int Generation;
        public uint TickCount;
        public int SliceCount;
        public int Slice;
        public int EventCount;
        public short WatchSlot;
        public BtStatus LastStatus;
        internal BtAgentFlags Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BtTreeHeader
    {
        public int NodeOffset;
        public int NodeCount;
        public int ScoreOffset;
        public int ScratchInitOffset;
        public int ScratchSize;
        public int SlotCount;
    }

    /// <summary>Builds the due list: active agents whose slice is due, woken, stepped or carried over by the cap.</summary>
    [BurstCompile(CompileSynchronously = true)]
    internal struct BtDueListJob : IJob
    {
        public NativeArray<BtAgentState> States;
        public NativeArray<int> Due;
        /// <summary>[0] due count (out), [1] round-robin cursor (in/out).</summary>
        public NativeArray<int> Control;
        public int Capacity;
        public long FrameIndex;
        public int MaxTicks;

        public void Execute()
        {
            int count = 0;
            int cursor = Control[1];
            if (cursor < 0 || cursor >= Capacity)
                cursor = 0;
            int nextCursor = cursor;
            bool capped = false;

            for (int n = 0; n < Capacity; n++)
            {
                int i = cursor + n;
                if (i >= Capacity)
                    i -= Capacity;

                BtAgentState state = States[i];
                if ((state.Flags & BtAgentFlags.Alive) == 0)
                    continue;

                state.Flags &= ~BtAgentFlags.Ticked;
                state.EventCount = 0;

                bool active = (state.Flags & BtAgentFlags.Active) != 0;
                bool step = (state.Flags & BtAgentFlags.Step) != 0;
                bool held = (state.Flags & BtAgentFlags.Hold) != 0 && !step;
                if (active && !held)
                {
                    bool due = step
                        || (state.Flags & (BtAgentFlags.Woken | BtAgentFlags.Pending)) != 0
                        || BtTimeSlicing.IsSliceDue(FrameIndex, state.Slice, state.SliceCount);

                    if (due)
                    {
                        if (count < MaxTicks)
                        {
                            Due[count++] = i;
                            state.Flags &= ~(BtAgentFlags.Woken | BtAgentFlags.Pending | BtAgentFlags.Step);
                        }
                        else
                        {
                            if (!capped)
                            {
                                capped = true;
                                nextCursor = i;
                            }

                            state.Flags |= BtAgentFlags.Pending;
                        }
                    }
                }

                States[i] = state;
            }

            Control[0] = count;
            Control[1] = capped ? nextCursor : 0;
        }
    }

    /// <summary>The interpreter: evaluates one due agent per index, from the root, with the managed runtime's semantics.</summary>
    [BurstCompile(CompileSynchronously = true)]
    internal unsafe struct BtTickJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<int> Due;
        [ReadOnly] public NativeArray<BtTreeHeader> Trees;
        [ReadOnly] public NativeArray<BtNodeData> Nodes;
        [ReadOnly] public NativeArray<BtScoreData> Scores;
        [ReadOnly] public NativeArray<FunctionPointer<BtLeafFunction>> Kernels;

        [NativeDisableParallelForRestriction] public NativeArray<BtAgentState> States;
        [NativeDisableParallelForRestriction] public NativeArray<BtSlot> Blackboard;
        [NativeDisableParallelForRestriction] public NativeArray<int> Scratch;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Intents;
        [NativeDisableParallelForRestriction] public NativeArray<byte> Events;
        [NativeDisableParallelForRestriction] public NativeArray<BtWatchHeader> WatchHeaders;
        [NativeDisableParallelForRestriction] public NativeArray<BtTraceRecord> TraceRecords;
        [NativeDisableParallelForRestriction] public NativeArray<BtTraceTick> TraceTicks;

        [NativeDisableUnsafePtrRestriction] public void* WorldData;
        public int WorldSize;
        public int SlotStride;
        public int ScratchStride;
        public int IntentSize;
        public int EventSize;
        public int EventsPerTick;
        public int RecordCapacity;
        public int TickCapacity;
        public double Time;
        public float DeltaTime;
        public BtTimeoutClock TimeoutClock;

        private struct Frame
        {
            public int Node;
            public int Cursor;
            public int Accumulator;
        }

        public void Execute(int index)
        {
            int agent = Due[index];
            BtAgentState* state = (BtAgentState*)States.GetUnsafePtr() + agent;
            BtTreeHeader tree = Trees[state->Tree];

            var context = new BtLeafContext
            {
                blackboard = (BtSlot*)Blackboard.GetUnsafePtr() + (long)agent * SlotStride,
                slotCount = tree.SlotCount,
                world = WorldData,
                worldSize = WorldSize,
                intent = (byte*)Intents.GetUnsafePtr() + (long)agent * IntentSize,
                intentSize = IntentSize,
                events = (byte*)Events.GetUnsafePtr() + (long)agent * EventSize * EventsPerTick,
                eventCount = &state->EventCount,
                eventSize = EventSize,
                eventCapacity = EventsPerTick,
                random = &state->Random,
                AgentIndex = agent,
                ActorId = state->ActorId,
                Time = Time,
                FrameDeltaTime = DeltaTime,
                DeltaTime = (state->Flags & BtAgentFlags.HasTicked) != 0 ? math.max(0f, (float)(Time - state->LastTickTime)) : DeltaTime,
                TickIndex = state->TickCount,
            };

            BtTraceSink sink = default;
            if (state->WatchSlot >= 0)
            {
                int slot = state->WatchSlot;
                sink.Records = (BtTraceRecord*)TraceRecords.GetUnsafePtr() + (long)slot * RecordCapacity;
                sink.RecordCapacity = RecordCapacity;
                sink.Ticks = (BtTraceTick*)TraceTicks.GetUnsafePtr() + (long)slot * TickCapacity;
                sink.TickCapacity = TickCapacity;
                sink.Header = (BtWatchHeader*)WatchHeaders.GetUnsafePtr() + slot;
                sink.EventData = context.events;
                sink.EventSize = EventSize;
                sink.Begin((int)state->TickCount);
                context.trace = &sink;
            }

            float timeoutDelta = TimeoutClock == BtTimeoutClock.FrameDelta ? DeltaTime : context.DeltaTime;
            int* scratch = (int*)Scratch.GetUnsafePtr() + (long)agent * ScratchStride;
            BtStatus result = Run(tree, scratch, timeoutDelta, ref context);

            if (context.trace != null)
                sink.End(Time, result);

            state->LastStatus = result;
            state->TickCount++;
            state->LastTickTime = Time;
            state->Flags |= BtAgentFlags.Ticked | BtAgentFlags.HasTicked;
        }

        private BtStatus Run(BtTreeHeader tree, int* scratch, float timeoutDelta, ref BtLeafContext context)
        {
            BtNodeData* nodes = (BtNodeData*)Nodes.GetUnsafeReadOnlyPtr() + tree.NodeOffset;
            BtScoreData* scores = (BtScoreData*)Scores.GetUnsafeReadOnlyPtr() + tree.ScoreOffset;
            Frame* stack = stackalloc Frame[BtTreeCompiler.MaxDepthLimit];
            int sp = 0;
            stack[sp++] = new Frame { Node = 0 };
            bool hasResult = false;
            BtStatus result = BtStatus.Failed;

            while (true)
            {
                if (!hasResult)
                {
                    Frame* frame = stack + sp - 1;
                    BtNodeData* node = nodes + frame->Node;
                    switch (node->Kind)
                    {
                        case BtNodeKind.Leaf:
                            result = ToStatus(Call(node->Kernel, frame->Node, node->Scratch, node->Flags,
                                node->P0, node->P1, node->P2, node->P3, scratch, ref context));
                            hasResult = true;
                            break;

                        case BtNodeKind.ClearSlot:
                            context.NodeIndex = frame->Node;
                            context.SetSlot(node->P0, default);
                            result = BtStatus.Success;
                            hasResult = true;
                            break;

                        case BtNodeKind.Sequence:
                        case BtNodeKind.Selector:
                        case BtNodeKind.Parallel:
                            if (node->ChildCount == 0)
                            {
                                result = node->Kind == BtNodeKind.Selector ? BtStatus.Failed : BtStatus.Success;
                                hasResult = true;
                            }
                            else
                            {
                                frame->Cursor = frame->Node + 1;
                                frame->Accumulator = 0;
                                stack[sp++] = new Frame { Node = frame->Cursor };
                            }
                            break;

                        case BtNodeKind.Utility:
                        {
                            int best = int.MinValue;
                            int chosen = -1;
                            int child = frame->Node + 1;
                            for (int k = 0; k < node->ChildCount; k++)
                            {
                                BtScoreData* score = scores + node->ScoreStart + k;
                                int value = Call(score->Kernel, child, score->Scratch, score->ScratchCount,
                                    score->P0, score->P1, score->P2, score->P3, scratch, ref context);
                                if (context.trace != null)
                                    context.trace->WriteScore(child, value);
                                context.reasonCode = 0;
                                if (value > best)
                                {
                                    best = value;
                                    chosen = child;
                                }

                                child = nodes[child].End;
                            }

                            if (chosen < 0)
                            {
                                result = BtStatus.Failed;
                                hasResult = true;
                            }
                            else
                            {
                                frame->Cursor = chosen;
                                stack[sp++] = new Frame { Node = chosen };
                            }
                            break;
                        }

                        case BtNodeKind.Condition:
                            if (Call(node->Kernel, frame->Node, node->Scratch, node->Flags,
                                    node->P0, node->P1, node->P2, node->P3, scratch, ref context) == 0)
                            {
                                result = BtStatus.Failed;
                                hasResult = true;
                            }
                            else
                            {
                                context.reasonCode = 0;
                                stack[sp++] = new Frame { Node = frame->Node + 1 };
                            }
                            break;

                        case BtNodeKind.Repeat:
                            if (scratch[node->Scratch] <= 0)
                            {
                                result = BtStatus.Success;
                                hasResult = true;
                            }
                            else
                            {
                                stack[sp++] = new Frame { Node = frame->Node + 1 };
                            }
                            break;

                        case BtNodeKind.Timeout:
                            if (math.asfloat(scratch[node->Scratch]) <= 0f)
                            {
                                result = BtStatus.Failed;
                                hasResult = true;
                            }
                            else
                            {
                                stack[sp++] = new Frame { Node = frame->Node + 1 };
                            }
                            break;

                        default:
                            // Success, Failure, Running, Note: run the single child.
                            stack[sp++] = new Frame { Node = frame->Node + 1 };
                            break;
                    }

                    continue;
                }

                // The node on top of the stack finished with `result`.
                int finished = stack[sp - 1].Node;
                if (context.trace != null)
                    context.trace->WriteNode(finished, result, context.reasonCode, context.reasonValues);
                context.reasonCode = 0;

                sp--;
                if (sp == 0)
                    break;

                Frame* parentFrame = stack + sp - 1;
                BtNodeData* parent = nodes + parentFrame->Node;
                switch (parent->Kind)
                {
                    case BtNodeKind.Sequence:
                        if (result == BtStatus.Success)
                            Advance(parentFrame, parent, nodes, stack, ref sp, ref hasResult, ref result, BtStatus.Success);
                        break;

                    case BtNodeKind.Selector:
                        if (result == BtStatus.Failed)
                            Advance(parentFrame, parent, nodes, stack, ref sp, ref hasResult, ref result, BtStatus.Failed);
                        break;

                    case BtNodeKind.Parallel:
                        if (result == BtStatus.Success)
                            parentFrame->Accumulator++;
                        else if (result == BtStatus.Failed)
                            parentFrame->Accumulator--;

                        parentFrame->Cursor = nodes[parentFrame->Cursor].End;
                        if (parentFrame->Cursor >= parent->End)
                        {
                            int count = parent->ChildCount;
                            result = parentFrame->Accumulator == count
                                ? BtStatus.Success
                                : parentFrame->Accumulator == -count ? BtStatus.Failed : BtStatus.Running;
                        }
                        else
                        {
                            stack[sp++] = new Frame { Node = parentFrame->Cursor };
                            hasResult = false;
                        }
                        break;

                    case BtNodeKind.Success:
                        result = BtStatus.Success;
                        break;

                    case BtNodeKind.Failure:
                        result = BtStatus.Failed;
                        break;

                    case BtNodeKind.Running:
                        result = BtStatus.Running;
                        break;

                    case BtNodeKind.Repeat:
                        if (result == BtStatus.Success)
                        {
                            int remaining = --scratch[parent->Scratch];
                            if (remaining > 0)
                            {
                                stack[sp++] = new Frame { Node = parentFrame->Node + 1 };
                                hasResult = false;
                            }
                        }
                        break;

                    case BtNodeKind.Timeout:
                        if (result == BtStatus.Running)
                        {
                            float timer = math.asfloat(scratch[parent->Scratch]) - timeoutDelta;
                            scratch[parent->Scratch] = math.asint(timer);
                            result = timer > 0f ? BtStatus.Running : BtStatus.Failed;
                        }
                        break;

                    // Utility, Condition, Note: pass the child's result through.
                }
            }

            return result;
        }

        private static void Advance(
            Frame* frame,
            BtNodeData* node,
            BtNodeData* nodes,
            Frame* stack,
            ref int sp,
            ref bool hasResult,
            ref BtStatus result,
            BtStatus whenExhausted)
        {
            frame->Cursor = nodes[frame->Cursor].End;
            if (frame->Cursor >= node->End)
            {
                result = whenExhausted;
                return;
            }

            stack[sp++] = new Frame { Node = frame->Cursor };
            hasResult = false;
        }

        private int Call(
            int kernel,
            int nodeIndex,
            int scratchOffset,
            int scratchCount,
            int p0,
            int p1,
            int p2,
            int p3,
            int* scratch,
            ref BtLeafContext context)
        {
            context.NodeIndex = nodeIndex;
            context.Param0 = p0;
            context.Param1 = p1;
            context.Param2 = p2;
            context.Param3 = p3;
            context.scratch = scratchOffset >= 0 ? scratch + scratchOffset : null;
            context.scratchCount = scratchOffset >= 0 ? scratchCount : 0;
            context.reasonCode = 0;
            return Kernels[kernel].Invoke(ref context);
        }

        private static BtStatus ToStatus(int value)
        {
            return value == (int)BtStatus.Success || value == (int)BtStatus.Running
                ? (BtStatus)value
                : BtStatus.Failed;
        }
    }
}
