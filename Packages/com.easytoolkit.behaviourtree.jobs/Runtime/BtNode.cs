using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace Easy.BehaviourTree.Jobs
{
    public enum BtParamKind : byte
    {
        Int = 0,
        Float = 1,
        /// <summary>A blackboard key, resolved to its slot index when the tree is compiled.</summary>
        Slot = 2,
    }

    /// <summary>One kernel parameter (up to four per node). Ints, floats and bools convert implicitly.</summary>
    [Serializable]
    public readonly struct BtParam
    {
        public BtParam(BtParamKind kind, int value, string key)
        {
            Kind = kind;
            Value = value;
            Key = key;
        }

        public BtParamKind Kind { get; }
        public int Value { get; }
        public string Key { get; }

        public static BtParam Int(int value) => new BtParam(BtParamKind.Int, value, null);
        public static BtParam Float(float value) => new BtParam(BtParamKind.Float, math.asint(value), null);
        public static BtParam Bool(bool value) => new BtParam(BtParamKind.Int, value ? 1 : 0, null);
        public static BtParam Slot(string key) => new BtParam(BtParamKind.Slot, -1, key);

        public static implicit operator BtParam(int value) => Int(value);
        public static implicit operator BtParam(float value) => Float(value);
        public static implicit operator BtParam(bool value) => Bool(value);

        public override string ToString()
        {
            switch (Kind)
            {
                case BtParamKind.Float: return math.asfloat(Value).ToString(System.Globalization.CultureInfo.InvariantCulture);
                case BtParamKind.Slot: return "@" + Key;
                default: return Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>A score kernel call of one utility selector child.</summary>
    public sealed class BtScore
    {
        public BtScore(string kernelId, params BtParam[] parameters)
        {
            KernelId = kernelId ?? throw new ArgumentNullException(nameof(kernelId));
            Params = parameters ?? Array.Empty<BtParam>();
        }

        public string KernelId { get; }
        public BtParam[] Params { get; }
    }

    /// <summary>
    /// Authoring-time tree definition (managed). Build it in code or from assets, then compile it with
    /// <see cref="BtTreeCompiler"/>. Never used inside jobs.
    /// </summary>
    public sealed class BtNode
    {
        private BtNode(BtNodeKind kind)
        {
            Kind = kind;
        }

        public BtNodeKind Kind { get; }
        public string KernelId { get; private set; }
        public BtParam[] Params { get; private set; } = Array.Empty<BtParam>();
        public List<BtNode> Children { get; } = new List<BtNode>();
        public List<BtScore> Scores { get; } = new List<BtScore>();
        public string Key { get; private set; }
        public string Name { get; private set; }
        public string Description { get; private set; }
        public int RepeatCount { get; private set; }
        public float TimeoutSeconds { get; private set; }
        public string SlotKey { get; private set; }

        public static BtNode Leaf(string kernelId, params BtParam[] parameters)
        {
            return new BtNode(BtNodeKind.Leaf)
            {
                KernelId = kernelId ?? throw new ArgumentNullException(nameof(kernelId)),
                Params = parameters ?? Array.Empty<BtParam>(),
            };
        }

        public static BtNode Sequence(params BtNode[] children) => Composite(BtNodeKind.Sequence, children);
        public static BtNode Selector(params BtNode[] children) => Composite(BtNodeKind.Selector, children);
        public static BtNode Parallel(params BtNode[] children) => Composite(BtNodeKind.Parallel, children);

        /// <summary>Utility selector; add children with <see cref="Add(BtScore, BtNode)"/>.</summary>
        public static BtNode Utility() => new BtNode(BtNodeKind.Utility);

        /// <summary>Adds a child to a composite.</summary>
        public BtNode Add(BtNode child)
        {
            if (Kind != BtNodeKind.Sequence && Kind != BtNodeKind.Selector && Kind != BtNodeKind.Parallel)
                throw new InvalidOperationException($"Add(child) is for Sequence, Selector and Parallel, not {Kind}.");
            Children.Add(child ?? throw new ArgumentNullException(nameof(child)));
            return this;
        }

        /// <summary>Adds a scored child to a utility selector.</summary>
        public BtNode Add(BtScore score, BtNode child)
        {
            if (Kind != BtNodeKind.Utility)
                throw new InvalidOperationException("Add(score, child) is for Utility nodes.");
            Scores.Add(score ?? throw new ArgumentNullException(nameof(score)));
            Children.Add(child ?? throw new ArgumentNullException(nameof(child)));
            return this;
        }

        public static BtNode Condition(string ruleKernelId, BtNode child, params BtParam[] parameters)
        {
            var node = Decorator(BtNodeKind.Condition, child);
            node.KernelId = ruleKernelId ?? throw new ArgumentNullException(nameof(ruleKernelId));
            node.Params = parameters ?? Array.Empty<BtParam>();
            return node;
        }

        public static BtNode Success(BtNode child) => Decorator(BtNodeKind.Success, child);
        public static BtNode Failure(BtNode child) => Decorator(BtNodeKind.Failure, child);
        public static BtNode Running(BtNode child) => Decorator(BtNodeKind.Running, child);

        public static BtNode Repeat(int count, BtNode child)
        {
            var node = Decorator(BtNodeKind.Repeat, child);
            node.RepeatCount = count < 0 ? 0 : count;
            return node;
        }

        public static BtNode Timeout(float seconds, BtNode child)
        {
            var node = Decorator(BtNodeKind.Timeout, child);
            node.TimeoutSeconds = seconds < 0f ? 0f : seconds;
            return node;
        }

        /// <summary>Debug identity for the viewer and stable node ids (managed <c>NoteProxy</c>).</summary>
        public static BtNode Note(string key, string name, string description, BtNode child)
        {
            var node = Decorator(BtNodeKind.Note, child);
            node.Key = string.IsNullOrEmpty(key) ? name : key;
            node.Name = string.IsNullOrEmpty(name) ? node.Key : name;
            node.Description = description;
            return node;
        }

        public static BtNode Note(string name, BtNode child) => Note(null, name, null, child);

        public static BtNode ClearSlot(string key)
        {
            return new BtNode(BtNodeKind.ClearSlot)
            {
                SlotKey = key ?? throw new ArgumentNullException(nameof(key)),
            };
        }

        private static BtNode Composite(BtNodeKind kind, BtNode[] children)
        {
            var node = new BtNode(kind);
            if (children != null)
            {
                foreach (var child in children)
                    node.Children.Add(child ?? throw new ArgumentNullException(nameof(children), "Composite child is null."));
            }

            return node;
        }

        private static BtNode Decorator(BtNodeKind kind, BtNode child)
        {
            var node = new BtNode(kind);
            node.Children.Add(child ?? throw new ArgumentNullException(nameof(child), $"{kind} requires a child."));
            return node;
        }
    }
}
