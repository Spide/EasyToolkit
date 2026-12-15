using System;
using System.Collections.Generic;

namespace Easy.BehaviourTree.Jobs
{
    /// <summary>
    /// Fixed blackboard layout: every key gets a typed 16-byte slot. Keys are interned to slot indices when a tree is
    /// compiled, so jobs never see strings.
    /// </summary>
    public sealed class BtBlackboardSchema
    {
        private readonly List<Entry> entries = new List<Entry>();
        private readonly Dictionary<string, int> slots = new Dictionary<string, int>(StringComparer.Ordinal);

        public int Count => entries.Count;

        public int Add(string key, BtValueType type)
        {
            if (string.IsNullOrEmpty(key))
                throw new ArgumentException("Blackboard key must not be empty.", nameof(key));

            if (slots.TryGetValue(key, out int existing))
            {
                if (entries[existing].Type != type)
                    throw new InvalidOperationException(
                        $"Blackboard key '{key}' is already declared as {entries[existing].Type}, not {type}.");
                return existing;
            }

            int slot = entries.Count;
            entries.Add(new Entry(key, type));
            slots.Add(key, slot);
            return slot;
        }

        public bool TryGetSlot(string key, out int slot)
        {
            if (key == null)
            {
                slot = -1;
                return false;
            }

            return slots.TryGetValue(key, out slot);
        }

        public int SlotOf(string key)
        {
            if (!TryGetSlot(key, out int slot))
                throw new KeyNotFoundException($"Blackboard key '{key}' is not declared in the schema.");
            return slot;
        }

        public string KeyOf(int slot) => entries[slot].Key;
        public BtValueType TypeOf(int slot) => entries[slot].Type;

        public BtBlackboardSchema Clone()
        {
            var clone = new BtBlackboardSchema();
            foreach (var entry in entries)
                clone.Add(entry.Key, entry.Type);
            return clone;
        }

        public string Format(int slot, BtSlot value)
        {
            switch (TypeOf(slot))
            {
                case BtValueType.Bool: return value.Int != 0 ? "true" : "false";
                case BtValueType.Int: return value.Int.ToString(System.Globalization.CultureInfo.InvariantCulture);
                case BtValueType.Float: return value.Float.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                case BtValueType.Float3:
                    return string.Format(System.Globalization.CultureInfo.InvariantCulture, "({0:0.##}, {1:0.##}, {2:0.##})",
                        value.Float3.x, value.Float3.y, value.Float3.z);
                case BtValueType.Handle: return value.Handle.ToString();
                default: return value.Raw.ToString();
            }
        }

        private readonly struct Entry
        {
            public Entry(string key, BtValueType type)
            {
                Key = key;
                Type = type;
            }

            public string Key { get; }
            public BtValueType Type { get; }
        }
    }
}
