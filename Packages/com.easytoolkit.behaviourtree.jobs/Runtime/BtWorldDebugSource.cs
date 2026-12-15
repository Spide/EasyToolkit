using System;
using System.Collections.Generic;
using System.Globalization;

namespace Easy.BehaviourTree.Jobs
{
    /// <summary>
    /// Shows a <see cref="BtWorld"/> in the behaviour tree debugger window. Agent ids are agent indices.
    /// Registers itself with <see cref="BehaviourTreeDebugSources"/> while alive (when <c>register</c> is true).
    /// </summary>
    public sealed class BtWorldDebugSource : IBehaviourTreeDebugSource, IDisposable
    {
        private readonly BtWorld world;
        private readonly Func<BtAgentHandle, UnityEngine.Object> contextOf;
        private readonly List<BtTraceRecord> records = new List<BtTraceRecord>();
        private readonly HashSet<int> changedSlots = new HashSet<int>();
        private bool registered;

        public BtWorldDebugSource(
            BtWorld world,
            string displayName,
            Func<BtAgentHandle, UnityEngine.Object> contextOf = null,
            bool register = true)
        {
            this.world = world ?? throw new ArgumentNullException(nameof(world));
            DisplayName = string.IsNullOrEmpty(displayName) ? "Jobs behaviour trees" : displayName;
            this.contextOf = contextOf;
            if (register)
            {
                BehaviourTreeDebugSources.Register(this);
                registered = true;
            }
        }

        public string DisplayName { get; }
        public BtWorld World => world;

        /// <summary>The debugger reads the world only while no tick is scheduled; it shows nothing during a job.</summary>
        private bool Readable => !world.IsDisposed && !world.IsScheduled;

        public void GetAgents(List<BehaviourTreeDebugAgent> into)
        {
            into.Clear();
            if (!Readable)
                return;

            for (int i = 0; i < world.Capacity; i++)
            {
                var handle = world.HandleAt(i);
                if (handle.IsNull)
                    continue;

                var context = contextOf?.Invoke(handle);
                string tree = world.TreeOf(handle).Name;
                string label = context != null
                    ? $"{context.name} ({tree})"
                    : $"Agent {i} actor {world.ActorIdOf(handle)} ({tree})";
                into.Add(new BehaviourTreeDebugAgent(i, label, context));
            }
        }

        public bool IsAlive(int agentId) => Readable && !world.HandleAt(agentId).IsNull;

        public void GetNodes(int agentId, List<BehaviourTreeDebugNode> into)
        {
            into.Clear();
            if (!TryHandle(agentId, out var handle))
                return;

            foreach (var info in world.TreeOf(handle).NodeInfo)
                into.Add(new BehaviourTreeDebugNode(info.Index, info.Parent, info.Depth, info.Title, info.Kind.ToString(), info.Description));
        }

        public bool IsWatched(int agentId) => TryHandle(agentId, out var handle) && world.IsWatched(handle);

        public bool SetWatched(int agentId, bool watched)
        {
            if (!TryHandle(agentId, out var handle))
                return false;
            if (!watched)
            {
                world.Unwatch(handle);
                return true;
            }

            return world.Watch(handle);
        }

        public int GetHistoryLength(int agentId) => TryHandle(agentId, out var handle) ? world.TraceTickCount(handle) : 0;

        public bool TryGetTick(int agentId, int back, BehaviourTreeDebugTick into)
        {
            into.Clear();
            if (!TryHandle(agentId, out var handle) || !world.TryGetTraceTick(handle, back, out var tick, records))
                return false;

            var tree = world.TreeOf(handle);
            into.TickId = tick.Tick;
            into.Time = tick.Time;
            into.RootResult = tick.Status.ToResult();
            int order = 0;
            foreach (var record in records)
            {
                switch (record.Kind)
                {
                    case BtTraceKind.Node:
                    {
                        string reason = null;
                        if (record.Reason != 0 && record.Index >= 0 && record.Index < tree.NodeCount)
                            reason = tree.Registry.FormatReason(tree.NodeInfo[record.Index].Kernel, record.Reason, record.ReasonValues);
                        into.Results.Add(new BehaviourTreeDebugNodeResult(record.Index, record.Status.ToResult(), order++, reason));
                        break;
                    }
                    case BtTraceKind.Blackboard:
                        into.Events.Add(record.Index < tree.Schema.Count
                            ? $"Blackboard {tree.Schema.KeyOf(record.Index)} = {tree.Schema.Format(record.Index, new BtSlot { Raw = record.Data })}"
                            : $"Blackboard slot {record.Index} = {record.Data}");
                        break;
                    case BtTraceKind.Event:
                        into.Events.Add(string.Format(CultureInfo.InvariantCulture, "Event #{0} ({1}, {2}, {3}, {4})",
                            record.Index, record.Data.x, record.Data.y, record.Data.z, record.Data.w));
                        break;
                    case BtTraceKind.Score:
                        string title = record.Index >= 0 && record.Index < tree.NodeCount ? tree.NodeInfo[record.Index].Title : record.Index.ToString();
                        into.Events.Add($"Score {title} = {record.Data.x}");
                        break;
                }
            }

            return true;
        }

        public void GetBlackboard(int agentId, List<BehaviourTreeDebugValue> into)
        {
            into.Clear();
            if (!TryHandle(agentId, out var handle))
                return;

            changedSlots.Clear();
            if (world.IsWatched(handle) && world.TryGetTraceTick(handle, 0, out _, records))
            {
                foreach (var record in records)
                {
                    if (record.Kind == BtTraceKind.Blackboard)
                        changedSlots.Add(record.Index);
                }
            }

            var schema = world.TreeOf(handle).Schema;
            for (int slot = 0; slot < schema.Count; slot++)
                into.Add(new BehaviourTreeDebugValue(schema.KeyOf(slot), schema.Format(slot, world.GetSlot(handle, slot)), changedSlots.Contains(slot)));
        }

        public bool IsHeld(int agentId) => TryHandle(agentId, out var handle) && world.IsHeld(handle);

        public void SetHeld(int agentId, bool held)
        {
            if (TryHandle(agentId, out var handle))
                world.SetHold(handle, held);
        }

        public void Step(int agentId)
        {
            if (TryHandle(agentId, out var handle))
                world.Step(handle);
        }

        public void SetBreakpoint(int agentId, int nodeIndex, Result? result)
        {
            if (!TryHandle(agentId, out var handle))
                return;
            if (result.HasValue && nodeIndex >= 0)
                world.SetBreakpoint(handle, nodeIndex, result.Value.ToStatus());
            else
                world.ClearBreakpoint(handle);
        }

        public bool TryGetBreakpoint(int agentId, out int nodeIndex, out Result result)
        {
            result = Result.FAILED;
            nodeIndex = -1;
            if (!TryHandle(agentId, out var handle) || !world.TryGetBreakpoint(handle, out nodeIndex, out var status))
                return false;
            result = status.ToResult();
            return true;
        }

        private bool TryHandle(int agentId, out BtAgentHandle handle)
        {
            handle = Readable ? world.HandleAt(agentId) : BtAgentHandle.Null;
            return !handle.IsNull;
        }

        public void Dispose()
        {
            if (!registered)
                return;
            BehaviourTreeDebugSources.Unregister(this);
            registered = false;
        }
    }
}
