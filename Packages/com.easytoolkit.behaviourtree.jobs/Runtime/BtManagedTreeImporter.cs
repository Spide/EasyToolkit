using System;
using System.Collections.Generic;
using System.Reflection;

namespace Easy.BehaviourTree.Jobs
{
    /// <summary>Maps the game-specific parts of a managed tree to kernels.</summary>
    public interface IBtManagedNodeMapper
    {
        /// <summary>
        /// Called first for every managed node. Return true with a definition to replace the node (usually a
        /// <see cref="BtNode.Leaf"/>); return false to let the importer handle package node types.
        /// </summary>
        bool TryMapNode(object node, out BtNode mapped);

        /// <summary>The rule of a <c>ConditionDecorator</c> (a managed lambda) as a rule kernel.</summary>
        bool TryMapRule(object conditionDecorator, out string ruleKernelId, out BtParam[] parameters);

        /// <summary>The score of child <paramref name="childIndex"/> of a <c>UtilitySelector</c> as a score kernel.</summary>
        bool TryMapScore(object utilitySelector, int childIndex, out BtScore score);
    }

    /// <summary>
    /// Converts a managed tree built from package nodes (Sequence, Selector, Parallel, UtilitySelector, the decorators,
    /// NoteProxy, RemoveVariable) into a <see cref="BtNode"/> definition. Game nodes, rules and scores go through an
    /// <see cref="IBtManagedNodeMapper"/>. <c>ObservedProxyDecorator</c> wrappers are skipped.
    /// </summary>
    public static class BtManagedTreeImporter
    {
        public static BtNode Import<T, V>(INode<T, V> root, IBtManagedNodeMapper mapper) where T : IBlackboard<V>
        {
            return Import(root, mapper, null);
        }

        /// <param name="preorderIndex">Filled with the compiled preorder index of every imported managed node.</param>
        public static BtNode Import<T, V>(INode<T, V> root, IBtManagedNodeMapper mapper, IDictionary<object, int> preorderIndex)
            where T : IBlackboard<V>
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            if (mapper == null) throw new ArgumentNullException(nameof(mapper));
            int next = 0;
            return Convert(root, mapper, preorderIndex, ref next, "root");
        }

        private static BtNode Convert<T, V>(
            INode<T, V> node,
            IBtManagedNodeMapper mapper,
            IDictionary<object, int> indices,
            ref int next,
            string path) where T : IBlackboard<V>
        {
            if (node == null)
                throw new BtCompileException($"Null node at {path}.");

            while (node is ObservedProxyDecorator<T, V> observed)
                node = observed.Child ?? throw new BtCompileException($"Observed proxy without a child at {path}.");

            int index = next;
            if (mapper.TryMapNode(node, out var mapped))
            {
                if (mapped == null)
                    throw new BtCompileException($"Mapper returned null for {node.GetType().Name} at {path}.");
                indices?.Add(node, index);
                next += CountNodes(mapped);
                return mapped;
            }

            indices?.Add(node, index);
            next++;
            Type definition = node.GetType().IsGenericType ? node.GetType().GetGenericTypeDefinition() : null;
            string here = path + "/" + node.GetType().Name;

            if (definition == typeof(Sequence<,>) || definition == typeof(Selector<,>) || definition == typeof(Parallel<,>))
            {
                var composite = (CompositeNode<T, V>)node;
                var result = definition == typeof(Sequence<,>)
                    ? BtNode.Sequence()
                    : definition == typeof(Selector<,>) ? BtNode.Selector() : BtNode.Parallel();
                if (composite.Childs != null)
                {
                    for (int i = 0; i < composite.Childs.Count; i++)
                        result.Add(Convert(composite.Childs[i], mapper, indices, ref next, here + "[" + i + "]"));
                }
                return result;
            }

            if (definition == typeof(UtilitySelector<,>))
            {
                var utility = (UtilitySelector<T, V>)node;
                var result = BtNode.Utility();
                int count = utility.Childs?.Count ?? 0;
                for (int i = 0; i < count; i++)
                {
                    if (!mapper.TryMapScore(node, i, out var score) || score == null)
                        throw new BtCompileException($"No score kernel for utility child {i} at {here}.");
                    result.Add(score, Convert(utility.Childs[i], mapper, indices, ref next, here + "[" + i + "]"));
                }
                return result;
            }

            if (definition == typeof(ConditionDecorator<,>))
            {
                if (!mapper.TryMapRule(node, out string rule, out var parameters) || rule == null)
                    throw new BtCompileException($"No rule kernel for the condition at {here}.");
                var child = Convert(((DecoratorNode<T, V>)node).Child, mapper, indices, ref next, here);
                return BtNode.Condition(rule, child, parameters ?? Array.Empty<BtParam>());
            }

            if (definition == typeof(NoteProxy<,>))
            {
                var note = (NoteProxy<T, V>)node;
                if (note.Proxy != null)
                    throw new BtCompileException($"NoteProxy with a custom proxy function at {here} cannot run in jobs.");
                return BtNode.Note(note.Key, note.Name, note.Description, Convert(note.Child, mapper, indices, ref next, here));
            }

            if (definition == typeof(ProxyDecorator<,>))
            {
                var proxy = (ProxyDecorator<T, V>)node;
                if (proxy.Proxy != null)
                    throw new BtCompileException($"ProxyDecorator with a custom proxy function at {here} cannot run in jobs; map it.");
                return BtNode.Note(null, "Proxy", null, Convert(proxy.Child, mapper, indices, ref next, here));
            }

            if (definition == typeof(SuccessDecorator<,>))
                return BtNode.Success(Convert(((DecoratorNode<T, V>)node).Child, mapper, indices, ref next, here));
            if (definition == typeof(FailureDecorator<,>))
                return BtNode.Failure(Convert(((DecoratorNode<T, V>)node).Child, mapper, indices, ref next, here));
            if (definition == typeof(RunningDecorator<,>))
                return BtNode.Running(Convert(((DecoratorNode<T, V>)node).Child, mapper, indices, ref next, here));

            if (definition == typeof(RepeatDecorator<,>))
            {
                int count = (int)ReadField(node, "initialCount");
                return BtNode.Repeat(count, Convert(((DecoratorNode<T, V>)node).Child, mapper, indices, ref next, here));
            }

            if (definition == typeof(TimeoutDecorator<,>))
            {
                float seconds = (float)ReadField(node, "initialTimer");
                return BtNode.Timeout(seconds, Convert(((DecoratorNode<T, V>)node).Child, mapper, indices, ref next, here));
            }

            if (definition == typeof(RemoveVariable<,>))
            {
                object key = ReadField(node, "keyToDelete");
                return BtNode.ClearSlot(key?.ToString() ?? string.Empty);
            }

            throw new BtCompileException($"Node type {node.GetType().Name} at {path} is not supported by the jobs runtime; map it.");
        }

        private static object ReadField(object node, string name)
        {
            var field = node.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field == null)
                throw new BtCompileException($"{node.GetType().Name} has no field '{name}'.");
            return field.GetValue(node);
        }

        private static int CountNodes(BtNode node)
        {
            int count = 1;
            foreach (var child in node.Children)
                count += CountNodes(child);
            return count;
        }
    }
}
