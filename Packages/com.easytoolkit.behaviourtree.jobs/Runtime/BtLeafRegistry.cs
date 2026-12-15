using System;
using System.Collections.Generic;
using System.Globalization;
using Unity.Burst;
using Unity.Collections;
using Unity.Mathematics;

namespace Easy.BehaviourTree.Jobs
{
    /// <summary>
    /// Kernel table of one runtime. An instance (no singleton): the adapter builds it on load, so it survives domain
    /// reloads by being rebuilt. Kernels are compiled to Burst function pointers when registered.
    /// </summary>
    public sealed class BtLeafRegistry : IDisposable
    {
        private readonly List<Entry> entries = new List<Entry>();
        private readonly Dictionary<string, int> byId = new Dictionary<string, int>(StringComparer.Ordinal);
        private NativeArray<FunctionPointer<BtLeafFunction>> pointers;
        private bool dirty = true;

        public int Count => entries.Count;
        public int Version { get; private set; }

        /// <summary>Registers a kernel under a stable string id.</summary>
        /// <param name="id">Stable id used by authoring, for example "Combat.HasThreat".</param>
        /// <param name="kind">Leaf, rule or score.</param>
        /// <param name="function">A static method marked [BurstCompile] in a [BurstCompile] class.</param>
        /// <param name="scratchInts">Per-agent, per-node ints the kernel may keep between ticks.</param>
        /// <param name="reasons">Optional reason texts by code; {0}..{3} format the reason values.</param>
        /// <param name="parameterNames">Optional names of Param0..3 for the viewer.</param>
        public int Register(
            string id,
            BtKernelKind kind,
            BtLeafFunction function,
            int scratchInts = 0,
            IReadOnlyDictionary<int, string> reasons = null,
            params string[] parameterNames)
        {
            if (string.IsNullOrEmpty(id))
                throw new ArgumentException("Kernel id must not be empty.", nameof(id));
            if (function == null)
                throw new ArgumentNullException(nameof(function));
            if (scratchInts < 0 || scratchInts > 255)
                throw new ArgumentOutOfRangeException(nameof(scratchInts));
            if (byId.ContainsKey(id))
                throw new InvalidOperationException($"Kernel '{id}' is already registered.");

            FunctionPointer<BtLeafFunction> pointer;
            try
            {
                pointer = BurstCompiler.CompileFunctionPointer(function);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"Kernel '{id}' could not be compiled as a Burst function pointer. Use a static method marked " +
                    "[BurstCompile] inside a class marked [BurstCompile], with only blittable data.", exception);
            }

            int index = entries.Count;
            entries.Add(new Entry(id, kind, pointer, function, scratchInts, reasons, parameterNames));
            byId.Add(id, index);
            dirty = true;
            Version++;
            return index;
        }

        public bool TryGetIndex(string id, out int index)
        {
            if (id == null)
            {
                index = -1;
                return false;
            }

            return byId.TryGetValue(id, out index);
        }

        public string IdOf(int index) => entries[index].Id;
        public BtKernelKind KindOf(int index) => entries[index].Kind;
        public int ScratchOf(int index) => entries[index].ScratchInts;

        public string ParameterName(int index, int parameter)
        {
            var names = entries[index].ParameterNames;
            return names != null && parameter < names.Length ? names[parameter] : null;
        }

        /// <summary>Formats a reason recorded by <see cref="BtLeafContext.Explain"/>; null when there is none.</summary>
        public string FormatReason(int index, int code, float4 values)
        {
            if (code == 0)
                return null;

            if (index >= 0 && index < entries.Count && entries[index].Reasons != null
                && entries[index].Reasons.TryGetValue(code, out string text) && text != null)
            {
                try
                {
                    return string.Format(CultureInfo.InvariantCulture, text, values.x, values.y, values.z, values.w);
                }
                catch (FormatException)
                {
                    return text;
                }
            }

            return string.Format(CultureInfo.InvariantCulture, "reason {0} ({1:0.##}, {2:0.##}, {3:0.##}, {4:0.##})",
                code, values.x, values.y, values.z, values.w);
        }

        internal NativeArray<FunctionPointer<BtLeafFunction>> GetPointers()
        {
            if (!dirty && pointers.IsCreated)
                return pointers;

            if (pointers.IsCreated)
                pointers.Dispose();

            pointers = new NativeArray<FunctionPointer<BtLeafFunction>>(Math.Max(1, entries.Count), Allocator.Persistent);
            for (int i = 0; i < entries.Count; i++)
                pointers[i] = entries[i].Pointer;
            dirty = false;
            return pointers;
        }

        public void Dispose()
        {
            if (pointers.IsCreated)
                pointers.Dispose();
        }

        private sealed class Entry
        {
            public Entry(
                string id,
                BtKernelKind kind,
                FunctionPointer<BtLeafFunction> pointer,
                BtLeafFunction function,
                int scratchInts,
                IReadOnlyDictionary<int, string> reasons,
                string[] parameterNames)
            {
                Id = id;
                Kind = kind;
                Pointer = pointer;
                Function = function;
                ScratchInts = scratchInts;
                Reasons = reasons;
                ParameterNames = parameterNames;
            }

            public string Id { get; }
            public BtKernelKind Kind { get; }
            public FunctionPointer<BtLeafFunction> Pointer { get; }
            // Keeps the delegate alive while a managed (non-Burst) function pointer is in use.
            public BtLeafFunction Function { get; }
            public int ScratchInts { get; }
            public IReadOnlyDictionary<int, string> Reasons { get; }
            public string[] ParameterNames { get; }
        }
    }
}
