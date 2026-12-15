using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Mathematics;

namespace Easy.BehaviourTree.Jobs
{
    /// <summary>Viewer and trace metadata of one compiled node (managed, never used in jobs).</summary>
    public sealed class BtTreeNodeInfo
    {
        public int Index { get; internal set; }
        public int Parent { get; internal set; }
        public int Depth { get; internal set; }
        public BtNodeKind Kind { get; internal set; }
        public string Title { get; internal set; }
        public string Description { get; internal set; }
        public string Key { get; internal set; }
        public string KernelId { get; internal set; }
        public int Kernel { get; internal set; } = -1;
        /// <summary>
        /// FNV-1a hash of the full path from the root: the tree name, then for every ancestor its note key (or kind and
        /// child index). A note key reused in several places gets distinct ids because the paths differ; repeats under one
        /// parent are numbered (#2, #3). Stable across rebuilds while the authored structure is unchanged.
        /// </summary>
        public uint StableId { get; internal set; }
        public string Path { get; internal set; }
        public IReadOnlyList<int> Children { get; internal set; }
    }

    /// <summary>
    /// An immutable compiled tree: flat preorder nodes, utility score table and scratch layout, shared by every agent
    /// that runs it. Dispose it when no world uses it any more (worlds keep their own copy once registered).
    /// </summary>
    public sealed class BtCompiledTree : IDisposable
    {
        internal BtCompiledTree(
            string name,
            BtBlackboardSchema schema,
            BtLeafRegistry registry,
            BtNodeData[] nodes,
            BtScoreData[] scores,
            int[] scratchInit,
            BtTreeNodeInfo[] info,
            int maxDepth)
        {
            Name = name;
            Schema = schema;
            Registry = registry;
            Nodes = new NativeArray<BtNodeData>(nodes, Allocator.Persistent);
            Scores = new NativeArray<BtScoreData>(scores.Length == 0 ? new BtScoreData[1] : scores, Allocator.Persistent);
            ScratchInit = new NativeArray<int>(scratchInit.Length == 0 ? new int[1] : scratchInit, Allocator.Persistent);
            ScoreCount = scores.Length;
            ScratchSize = scratchInit.Length;
            NodeInfo = info;
            MaxDepth = maxDepth;
        }

        public string Name { get; }
        public BtBlackboardSchema Schema { get; }
        public BtLeafRegistry Registry { get; }
        public NativeArray<BtNodeData> Nodes { get; private set; }
        public NativeArray<BtScoreData> Scores { get; private set; }
        public NativeArray<int> ScratchInit { get; private set; }
        public int NodeCount => NodeInfo.Count;
        public int ScoreCount { get; }
        public int ScratchSize { get; }
        public int SlotCount => Schema.Count;
        public int MaxDepth { get; }
        public IReadOnlyList<BtTreeNodeInfo> NodeInfo { get; }

        public bool IsCreated => Nodes.IsCreated;

        public int FindByKey(string key)
        {
            for (int i = 0; i < NodeInfo.Count; i++)
            {
                if (string.Equals(NodeInfo[i].Key, key, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }

        public void Dispose()
        {
            if (Nodes.IsCreated) Nodes.Dispose();
            if (Scores.IsCreated) Scores.Dispose();
            if (ScratchInit.IsCreated) ScratchInit.Dispose();
        }
    }

    public sealed class BtCompileException : Exception
    {
        public BtCompileException(string message) : base(message)
        {
        }
    }

    /// <summary>Compiles a <see cref="BtNode"/> definition into a <see cref="BtCompiledTree"/>, validating it.</summary>
    public static class BtTreeCompiler
    {
        /// <summary>Deepest tree the interpreter accepts (its explicit stack size).</summary>
        public const int MaxDepthLimit = 64;
        public const int MaxNodes = short.MaxValue;

        public static BtCompiledTree Compile(string treeName, BtNode root, BtLeafRegistry registry, BtBlackboardSchema schema)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            if (schema == null) throw new ArgumentNullException(nameof(schema));

            var state = new State(treeName ?? "Tree", registry, schema);
            state.Emit(root, -1, 0, 0, treeName ?? "Tree");

            if (state.Errors.Count > 0)
                throw new BtCompileException($"Tree '{treeName}' failed to compile:\n- " + string.Join("\n- ", state.Errors));

            foreach (var info in state.Info)
                info.Children = state.ChildLists[info.Index];

            return new BtCompiledTree(
                treeName,
                schema.Clone(),
                registry,
                state.Nodes.ToArray(),
                state.Scores.ToArray(),
                state.Scratch.ToArray(),
                state.Info.ToArray(),
                state.MaxDepth);
        }

        private sealed class State
        {
            public State(string treeName, BtLeafRegistry registry, BtBlackboardSchema schema)
            {
                TreeName = treeName;
                Registry = registry;
                Schema = schema;
            }

            public string TreeName { get; }
            public BtLeafRegistry Registry { get; }
            public BtBlackboardSchema Schema { get; }
            public List<BtNodeData> Nodes { get; } = new List<BtNodeData>();
            public List<BtScoreData> Scores { get; } = new List<BtScoreData>();
            public List<int> Scratch { get; } = new List<int>();
            public List<BtTreeNodeInfo> Info { get; } = new List<BtTreeNodeInfo>();
            public List<List<int>> ChildLists { get; } = new List<List<int>>();
            public List<string> Errors { get; } = new List<string>();
            public int MaxDepth { get; private set; }
            private readonly HashSet<BtNode> path = new HashSet<BtNode>();
            private readonly HashSet<string> usedPaths = new HashSet<string>(StringComparer.Ordinal);

            public void Emit(BtNode node, int parent, int depth, int childIndex, string parentPath)
            {
                if (!path.Add(node))
                {
                    Errors.Add($"Cycle at {parentPath}.");
                    return;
                }

                try
                {
                    EmitNode(node, parent, depth, childIndex, parentPath);
                }
                finally
                {
                    path.Remove(node);
                }
            }

            private void EmitNode(BtNode node, int parent, int depth, int childIndex, string parentPath)
            {
                if (depth + 1 > MaxDepthLimit)
                {
                    Errors.Add($"Tree is deeper than {MaxDepthLimit} at {parentPath}.");
                    return;
                }

                if (Nodes.Count >= MaxNodes)
                {
                    Errors.Add($"Tree has more than {MaxNodes} nodes.");
                    return;
                }

                MaxDepth = Math.Max(MaxDepth, depth + 1);
                string segment = node.Kind == BtNodeKind.Note && !string.IsNullOrEmpty(node.Key)
                    ? node.Key
                    : $"{node.Kind}[{childIndex}]";
                string nodePath = parentPath + "/" + segment;
                // A node asset shared under the same parent repeats its key: number the repeats so ids stay unique.
                if (!usedPaths.Add(nodePath))
                {
                    int occurrence = 2;
                    while (!usedPaths.Add(nodePath + "#" + occurrence))
                        occurrence++;
                    nodePath += "#" + occurrence;
                }

                int index = Nodes.Count;
                var data = new BtNodeData { Kind = node.Kind, Kernel = -1, Scratch = -1, ScoreStart = -1 };
                var info = new BtTreeNodeInfo
                {
                    Index = index,
                    Parent = parent,
                    Depth = depth,
                    Kind = node.Kind,
                    Key = node.Key,
                    KernelId = node.KernelId,
                    Path = nodePath,
                    StableId = Fnv1a(nodePath),
                    Description = node.Description,
                };
                Nodes.Add(data);
                Info.Add(info);
                ChildLists.Add(new List<int>());
                if (parent >= 0)
                    ChildLists[parent].Add(index);

                switch (node.Kind)
                {
                    case BtNodeKind.Leaf:
                        ExpectChildren(node, 0, nodePath);
                        data.Kernel = ResolveKernel(node.KernelId, BtKernelKind.Leaf, nodePath);
                        data.Scratch = AllocateKernelScratch(data.Kernel);
                        data.Flags = (byte)KernelScratch(data.Kernel);
                        ResolveParams(node.Params, ref data.P0, ref data.P1, ref data.P2, ref data.P3, nodePath);
                        info.Kernel = data.Kernel;
                        info.Title = node.KernelId;
                        info.Description = info.Description ?? FormatParams(node.Params);
                        break;
                    case BtNodeKind.Condition:
                        ExpectChildren(node, 1, nodePath);
                        data.Kernel = ResolveKernel(node.KernelId, BtKernelKind.Rule, nodePath);
                        data.Scratch = AllocateKernelScratch(data.Kernel);
                        data.Flags = (byte)KernelScratch(data.Kernel);
                        ResolveParams(node.Params, ref data.P0, ref data.P1, ref data.P2, ref data.P3, nodePath);
                        info.Kernel = data.Kernel;
                        info.Title = "If " + node.KernelId;
                        info.Description = info.Description ?? FormatParams(node.Params);
                        break;
                    case BtNodeKind.Utility:
                        if (node.Scores.Count != node.Children.Count)
                            Errors.Add($"Utility at {nodePath} has {node.Children.Count} children but {node.Scores.Count} scores.");
                        data.ScoreStart = Scores.Count;
                        foreach (var score in node.Scores)
                        {
                            var scoreData = new BtScoreData { Kernel = ResolveKernel(score.KernelId, BtKernelKind.Score, nodePath) };
                            scoreData.Scratch = AllocateKernelScratch(scoreData.Kernel);
                            scoreData.ScratchCount = KernelScratch(scoreData.Kernel);
                            ResolveParams(score.Params, ref scoreData.P0, ref scoreData.P1, ref scoreData.P2, ref scoreData.P3, nodePath);
                            Scores.Add(scoreData);
                        }
                        info.Title = "Utility";
                        break;
                    case BtNodeKind.Repeat:
                        ExpectChildren(node, 1, nodePath);
                        data.Scratch = Scratch.Count;
                        data.P0 = node.RepeatCount;
                        Scratch.Add(node.RepeatCount);
                        info.Title = "Repeat x" + node.RepeatCount;
                        break;
                    case BtNodeKind.Timeout:
                        ExpectChildren(node, 1, nodePath);
                        data.Scratch = Scratch.Count;
                        data.P0 = math.asint(node.TimeoutSeconds);
                        Scratch.Add(math.asint(node.TimeoutSeconds));
                        info.Title = "Timeout " + node.TimeoutSeconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " s";
                        break;
                    case BtNodeKind.Note:
                        ExpectChildren(node, 1, nodePath);
                        info.Title = node.Name;
                        break;
                    case BtNodeKind.ClearSlot:
                        ExpectChildren(node, 0, nodePath);
                        if (!Schema.TryGetSlot(node.SlotKey, out data.P0))
                            Errors.Add($"Blackboard key '{node.SlotKey}' at {nodePath} is not in the schema.");
                        info.Title = "Clear " + node.SlotKey;
                        break;
                    case BtNodeKind.Success:
                    case BtNodeKind.Failure:
                    case BtNodeKind.Running:
                        ExpectChildren(node, 1, nodePath);
                        info.Title = node.Kind.ToString();
                        break;
                    default:
                        info.Title = node.Kind.ToString();
                        break;
                }

                if (node.Children.Count > ushort.MaxValue)
                    Errors.Add($"{node.Kind} at {nodePath} has too many children.");
                data.ChildCount = (ushort)Math.Min(node.Children.Count, ushort.MaxValue);

                for (int i = 0; i < node.Children.Count; i++)
                    Emit(node.Children[i], index, depth + 1, i, nodePath);

                data.End = Nodes.Count;
                Nodes[index] = data;
            }

            private void ExpectChildren(BtNode node, int count, string nodePath)
            {
                if (node.Children.Count != count)
                    Errors.Add($"{node.Kind} at {nodePath} needs {count} child(ren), has {node.Children.Count}.");
            }

            private int ResolveKernel(string id, BtKernelKind kind, string nodePath)
            {
                if (!Registry.TryGetIndex(id, out int kernel))
                {
                    Errors.Add($"Kernel '{id}' at {nodePath} is not registered.");
                    return -1;
                }

                if (Registry.KindOf(kernel) != kind)
                {
                    Errors.Add($"Kernel '{id}' at {nodePath} is a {Registry.KindOf(kernel)} kernel, a {kind} kernel is needed.");
                    return -1;
                }

                return kernel;
            }

            private int KernelScratch(int kernel) => kernel < 0 ? 0 : Registry.ScratchOf(kernel);

            private int AllocateKernelScratch(int kernel)
            {
                if (kernel < 0)
                    return -1;
                int size = Registry.ScratchOf(kernel);
                if (size == 0)
                    return -1;
                int offset = Scratch.Count;
                for (int i = 0; i < size; i++)
                    Scratch.Add(0);
                return offset;
            }

            private void ResolveParams(BtParam[] parameters, ref int p0, ref int p1, ref int p2, ref int p3, string nodePath)
            {
                if (parameters.Length > 4)
                    Errors.Add($"Node at {nodePath} has {parameters.Length} parameters; at most 4 are supported.");

                for (int i = 0; i < parameters.Length && i < 4; i++)
                {
                    int value = parameters[i].Value;
                    if (parameters[i].Kind == BtParamKind.Slot && !Schema.TryGetSlot(parameters[i].Key, out value))
                        Errors.Add($"Blackboard key '{parameters[i].Key}' at {nodePath} is not in the schema.");

                    switch (i)
                    {
                        case 0: p0 = value; break;
                        case 1: p1 = value; break;
                        case 2: p2 = value; break;
                        default: p3 = value; break;
                    }
                }
            }

            private static string FormatParams(BtParam[] parameters)
            {
                if (parameters == null || parameters.Length == 0)
                    return null;
                var builder = new StringBuilder();
                for (int i = 0; i < parameters.Length; i++)
                {
                    if (i > 0) builder.Append(", ");
                    builder.Append(parameters[i]);
                }
                return builder.ToString();
            }
        }

        internal static uint Fnv1a(string text)
        {
            uint hash = 2166136261;
            foreach (char c in text)
            {
                hash ^= c;
                hash *= 16777619;
            }
            return hash;
        }
    }
}
