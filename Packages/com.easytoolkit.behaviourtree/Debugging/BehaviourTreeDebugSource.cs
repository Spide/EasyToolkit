using System;
using System.Collections.Generic;

namespace Easy.BehaviourTree
{
    /// <summary>An agent a debug source can show.</summary>
    public readonly struct BehaviourTreeDebugAgent
    {
        public BehaviourTreeDebugAgent(int id, string label, UnityEngine.Object context)
        {
            Id = id;
            Label = label;
            Context = context;
        }

        public int Id { get; }
        public string Label { get; }
        /// <summary>Scene object of the agent, if any (used for selection and ping).</summary>
        public UnityEngine.Object Context { get; }
    }

    /// <summary>One node of an agent's tree, in preorder.</summary>
    public readonly struct BehaviourTreeDebugNode
    {
        public BehaviourTreeDebugNode(int index, int parent, int depth, string title, string kind, string description)
        {
            Index = index;
            Parent = parent;
            Depth = depth;
            Title = title;
            Kind = kind;
            Description = description;
        }

        public int Index { get; }
        public int Parent { get; }
        public int Depth { get; }
        public string Title { get; }
        public string Kind { get; }
        public string Description { get; }
    }

    /// <summary>A node result within one tick; <see cref="Order"/> is the finish order.</summary>
    public readonly struct BehaviourTreeDebugNodeResult
    {
        public BehaviourTreeDebugNodeResult(int nodeIndex, Result result, int order, string reason)
        {
            NodeIndex = nodeIndex;
            Result = result;
            Order = order;
            Reason = reason;
        }

        public int NodeIndex { get; }
        public Result Result { get; }
        public int Order { get; }
        /// <summary>Why the node returned its result, when the node explained it; otherwise null.</summary>
        public string Reason { get; }
    }

    /// <summary>A blackboard entry formatted for display.</summary>
    public readonly struct BehaviourTreeDebugValue
    {
        public BehaviourTreeDebugValue(string key, string value, bool changedInTick)
        {
            Key = key;
            Value = value;
            ChangedInTick = changedInTick;
        }

        public string Key { get; }
        public string Value { get; }
        public bool ChangedInTick { get; }
    }

    /// <summary>One recorded tick of an agent.</summary>
    public sealed class BehaviourTreeDebugTick
    {
        public int TickId { get; set; }
        public double Time { get; set; }
        public Result? RootResult { get; set; }
        public List<BehaviourTreeDebugNodeResult> Results { get; } = new List<BehaviourTreeDebugNodeResult>();
        /// <summary>Other things that happened in the tick: blackboard writes, events, utility scores.</summary>
        public List<string> Events { get; } = new List<string>();

        public void Clear()
        {
            TickId = 0;
            Time = 0;
            RootResult = null;
            Results.Clear();
            Events.Clear();
        }
    }

    /// <summary>
    /// A runtime the behaviour tree debugger window can show: agents, their trees, a tick history, the blackboard,
    /// hold and step. Implemented by the Jobs runtime; other runtimes may implement it too.
    /// </summary>
    public interface IBehaviourTreeDebugSource
    {
        string DisplayName { get; }
        void GetAgents(List<BehaviourTreeDebugAgent> into);
        bool IsAlive(int agentId);
        void GetNodes(int agentId, List<BehaviourTreeDebugNode> into);

        bool IsWatched(int agentId);
        /// <summary>Watching turns on the agent's history recording. Returns false when it cannot be watched.</summary>
        bool SetWatched(int agentId, bool watched);

        /// <summary>Number of ticks in the history; index 0 of <see cref="TryGetTick"/> is the latest.</summary>
        int GetHistoryLength(int agentId);
        bool TryGetTick(int agentId, int back, BehaviourTreeDebugTick into);
        void GetBlackboard(int agentId, List<BehaviourTreeDebugValue> into);

        bool IsHeld(int agentId);
        void SetHeld(int agentId, bool held);
        void Step(int agentId);

        /// <summary>Holds the agent after a tick in which the node finished with the result; null clears.</summary>
        void SetBreakpoint(int agentId, int nodeIndex, Result? result);
        bool TryGetBreakpoint(int agentId, out int nodeIndex, out Result result);
    }

    /// <summary>Implemented by components so selecting their GameObject selects their agent in the debugger window.</summary>
    public interface IBehaviourTreeDebugTarget
    {
        bool TryGetDebugAgent(out IBehaviourTreeDebugSource source, out int agentId);
    }

    /// <summary>Sources the debugger window lists. Runtimes register while they exist and unregister when disposed.</summary>
    public static class BehaviourTreeDebugSources
    {
        private static readonly List<IBehaviourTreeDebugSource> sources = new List<IBehaviourTreeDebugSource>();

        public static IReadOnlyList<IBehaviourTreeDebugSource> All => sources;
        public static event Action Changed;

        public static void Register(IBehaviourTreeDebugSource source)
        {
            if (source == null || sources.Contains(source))
                return;
            sources.Add(source);
            Changed?.Invoke();
        }

        public static void Unregister(IBehaviourTreeDebugSource source)
        {
            if (sources.Remove(source))
                Changed?.Invoke();
        }
    }
}
