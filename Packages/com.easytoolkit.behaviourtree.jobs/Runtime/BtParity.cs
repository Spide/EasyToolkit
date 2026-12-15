using System;
using System.Collections.Generic;
using System.Text;

namespace Easy.BehaviourTree.Jobs
{
    /// <summary>One node finishing in a tick: the compiled preorder index and its result.</summary>
    public readonly struct BtNodeVisit : IEquatable<BtNodeVisit>
    {
        public BtNodeVisit(int node, BtStatus status)
        {
            Node = node;
            Status = status;
        }

        public int Node { get; }
        public BtStatus Status { get; }

        public bool Equals(BtNodeVisit other) => Node == other.Node && Status == other.Status;
        public override bool Equals(object obj) => obj is BtNodeVisit other && Equals(other);
        public override int GetHashCode() => (Node * 4) ^ (int)Status;
        public override string ToString() => Node + ":" + Status;
    }

    /// <summary>
    /// Golden-trace tools for parity tests between the managed runtime and the jobs runtime. Record the managed tree with
    /// <see cref="BtManagedTraceRecorder{T,V}"/>, read the jobs side with <see cref="ReadVisits"/> (the agent must be
    /// watched), and compare with <see cref="Compare"/>. Intents and world responses stay the adapter's business: script
    /// the world's answer (for example an intent status) per tick so both runtimes read the same input.
    /// </summary>
    public static class BtParity
    {
        /// <summary>Node visits of a watched agent's traced tick, in finish order. <paramref name="back"/> 0 = latest.</summary>
        public static bool ReadVisits(BtWorld world, BtAgentHandle agent, List<BtNodeVisit> into, int back = 0)
        {
            if (world == null) throw new ArgumentNullException(nameof(world));
            if (into == null) throw new ArgumentNullException(nameof(into));
            into.Clear();
            var records = new List<BtTraceRecord>();
            if (!world.TryGetTraceTick(agent, back, out _, records))
                return false;

            foreach (var record in records)
            {
                if (record.Kind == BtTraceKind.Node)
                    into.Add(new BtNodeVisit(record.Index, record.Status));
            }

            return true;
        }

        /// <summary>Returns null when both sequences are equal, otherwise a readable description of the first difference.</summary>
        public static string Compare(IReadOnlyList<BtNodeVisit> managed, IReadOnlyList<BtNodeVisit> jobs, IReadOnlyList<BtTreeNodeInfo> names = null)
        {
            int count = Math.Max(managed.Count, jobs.Count);
            for (int i = 0; i < count; i++)
            {
                bool hasManaged = i < managed.Count;
                bool hasJobs = i < jobs.Count;
                if (hasManaged && hasJobs && managed[i].Equals(jobs[i]))
                    continue;

                var builder = new StringBuilder();
                builder.Append("visit ").Append(i).Append(": managed ")
                    .Append(hasManaged ? Describe(managed[i], names) : "<none>")
                    .Append(", jobs ")
                    .Append(hasJobs ? Describe(jobs[i], names) : "<none>")
                    .Append("\nmanaged: ").Append(string.Join(" ", managed))
                    .Append("\njobs:    ").Append(string.Join(" ", jobs));
                return builder.ToString();
            }

            return null;
        }

        private static string Describe(BtNodeVisit visit, IReadOnlyList<BtTreeNodeInfo> names)
        {
            string title = names != null && visit.Node >= 0 && visit.Node < names.Count ? " " + names[visit.Node].Title : string.Empty;
            return visit.Node + title + " = " + visit.Status;
        }
    }

    /// <summary>
    /// Records a managed tree's node results in finish order with the compiled preorder index of each node
    /// (from <see cref="BtManagedTreeImporter.Import{T,V}(INode{T,V}, IBtManagedNodeMapper, IDictionary{object,int})"/>).
    /// <see cref="Wrap"/> rewires the managed tree in place; use it on a tree built for the test.
    /// </summary>
    public sealed class BtManagedTraceRecorder<T, V> where T : IBlackboard<V>
    {
        private readonly List<BtNodeVisit> visits = new List<BtNodeVisit>();

        public IReadOnlyList<BtNodeVisit> Visits => visits;

        public void Clear() => visits.Clear();

        /// <summary>Wraps every indexed node with a recording proxy; returns the new root to run.</summary>
        public INode<T, V> Wrap(INode<T, V> root, IReadOnlyDictionary<object, int> preorderIndex)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (preorderIndex == null) throw new ArgumentNullException(nameof(preorderIndex));
            return WrapNode(root, preorderIndex);
        }

        private INode<T, V> WrapNode(INode<T, V> node, IReadOnlyDictionary<object, int> indices)
        {
            while (node is ObservedProxyDecorator<T, V> observed)
                node = observed.Child;

            // Mapped game nodes are recorded as one visit; their own children are not imported.
            if (indices.TryGetValue(node, out int index))
            {
                if (node is CompositeNode<T, V> composite && composite.Childs != null)
                {
                    for (int i = 0; i < composite.Childs.Count; i++)
                    {
                        if (IsIndexed(composite.Childs[i], indices))
                            composite.Childs[i] = WrapNode(composite.Childs[i], indices);
                    }
                }
                else if (node is DecoratorNode<T, V> decorator && decorator.Child != null && IsIndexed(decorator.Child, indices))
                {
                    decorator.Child = WrapNode(decorator.Child, indices);
                }

                return new RecordingProxy(node, index, visits);
            }

            throw new ArgumentException($"Node {node.GetType().Name} has no preorder index; import the same tree first.");
        }

        private static bool IsIndexed(INode<T, V> node, IReadOnlyDictionary<object, int> indices)
        {
            while (node is ObservedProxyDecorator<T, V> observed)
                node = observed.Child;
            return node != null && indices.ContainsKey(node);
        }

        private sealed class RecordingProxy : DecoratorNode<T, V>
        {
            private readonly int index;
            private readonly List<BtNodeVisit> log;

            public RecordingProxy(INode<T, V> child, int index, List<BtNodeVisit> log) : base(child)
            {
                this.index = index;
                this.log = log;
            }

            public override Result Run()
            {
                var result = Child.Run();
                log.Add(new BtNodeVisit(index, result.ToStatus()));
                return result;
            }

            public override void Stop()
            {
                Child?.Stop();
            }
        }
    }
}
