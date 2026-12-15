using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace Easy.BehaviourTree.Jobs.Tests
{
    /// <summary>Golden-trace parity: the jobs interpreter visits the same nodes with the same results as the managed runtime.</summary>
    public class BtParityTests
    {
        private BtLeafRegistry registry;

        [SetUp]
        public void SetUp() => registry = BtTestKernels.CreateRegistry();

        [TearDown]
        public void TearDown() => registry.Dispose();

        private static BtBlackboardSchema Schema()
        {
            var schema = new BtBlackboardSchema();
            schema.Add("Target", BtValueType.Handle);
            return schema;
        }

        [Test]
        public void RandomTrees_MatchManagedRuntime_TickByTick()
        {
            float deltaTime = Time.deltaTime > 0f ? Time.deltaTime : 0.02f;
            int checkedTicks = 0, visits = 0;
            for (int seed = 1; seed <= 60; seed++)
            {
                using var table = new ScriptTable(24, 37, seed * 7919);
                var mapper = new ScriptMapper();
                var root = new RandomTreeBuilder(seed, table, mapper, deltaTime).Build(5);
                using var run = new ParityRun(root, mapper, table, registry, Schema(), new TestBlackboard(), Time.deltaTime);
                for (int tick = 0; tick < 80; tick++)
                {
                    if (tick % 23 == 22)
                        run.Stop();
                    string difference = run.Tick();
                    Assert.IsNull(difference, $"seed {seed}: {difference}");
                    visits += run.LastVisitCount;
                    checkedTicks++;
                }
            }

            Assert.Greater(visits, checkedTicks, "Random trees should visit more than the root on average.");
        }

        [TestCase(BtStatus.Success)]
        [TestCase(BtStatus.Failed)]
        [TestCase(BtStatus.Running)]
        public void EveryNodeKind_MatchesManagedRuntime(BtStatus leafStatus)
        {
            using var table = new ScriptTable(8, 1, 1);
            for (int column = 0; column < 8; column++)
                table.Set(0, column, leafStatus);
            for (int column = 0; column < 8; column++)
                table.SetScore(0, column, column);

            var mapper = new ScriptMapper();
            INode<TestBlackboard, string> Leaf(int column) => new ScriptedLeafNode(table, column);
            var utility = new UtilitySelector<TestBlackboard, string>();
            utility.AddChild(Leaf(3), _ => table.ManagedScore(3));
            utility.AddChild(Leaf(4), _ => table.ManagedScore(4));
            mapper.ScoreColumns[utility] = new List<int> { 3, 4 };
            var condition = new ConditionDecorator<TestBlackboard, string>(_ => table.ManagedResult(5) == Result.SUCCESS) { Child = Leaf(6) };
            mapper.RuleColumns[condition] = 5;

            var root = new Parallel<TestBlackboard, string>();
            root.AddChild(new Sequence<TestBlackboard, string> { Childs = { Leaf(0), Leaf(1) } });
            root.AddChild(new Selector<TestBlackboard, string> { Childs = { Leaf(1), Leaf(2) } });
            root.AddChild(utility);
            root.AddChild(condition);
            root.AddChild(new SuccessDecorator<TestBlackboard, string> { Child = Leaf(7) });
            root.AddChild(new FailureDecorator<TestBlackboard, string> { Child = Leaf(7) });
            root.AddChild(new RunningDecorator<TestBlackboard, string> { Child = Leaf(7) });
            root.AddChild(new RepeatDecorator<TestBlackboard, string>(3) { Child = Leaf(0) });
            root.AddChild(new TimeoutDecorator<TestBlackboard, string>(Time.deltaTime * 2.5f) { Child = Leaf(2) });
            root.AddChild(new NoteProxy<TestBlackboard, string>("k", "Note", "d") { Child = Leaf(0) });
            root.AddChild(new RemoveVariable<TestBlackboard, string>("Target"));
            root.AddChild(new Sequence<TestBlackboard, string>());
            root.AddChild(new Selector<TestBlackboard, string>());
            root.AddChild(new UtilitySelector<TestBlackboard, string>());

            using var run = new ParityRun(root, mapper, table, registry, Schema(), new TestBlackboard(), Time.deltaTime);
            for (int tick = 0; tick < 8; tick++)
            {
                if (tick == 5)
                    run.Stop();
                string difference = run.Tick();
                Assert.IsNull(difference, difference);
            }
        }

        /// <summary>
        /// The shape the Dead Winter combat assets build: a utility router over direct combat, a selector of the basic
        /// melee and weapon branches, each a sequence of threat, handling and execute leaves wrapped in notes.
        /// </summary>
        [Test]
        public void CombatTreeShape_MatchesManagedRuntime()
        {
            using var table = new ScriptTable(16, 41, 2026);
            var mapper = new ScriptMapper();
            int column = 0;

            INode<TestBlackboard, string> Note(string key, INode<TestBlackboard, string> child) =>
                new NoteProxy<TestBlackboard, string>(key, key, null) { Child = child };

            INode<TestBlackboard, string> Branch(string branch, string threat)
            {
                var sequence = new Sequence<TestBlackboard, string>();
                sequence.AddChild(Note($"character.combat.{branch}.{threat}.threat", new ScriptedLeafNode(table, column++)));
                sequence.AddChild(Note($"character.combat.{branch}.{threat}.handling", new ScriptedLeafNode(table, column++)));
                sequence.AddChild(Note($"character.combat.{branch}.{threat}.execute", new ScriptedActionNode(table, column++)));
                return Note($"character.combat.{branch}", sequence);
            }

            INode<TestBlackboard, string> Combat(string threat)
            {
                var utility = new UtilitySelector<TestBlackboard, string>();
                var scores = new List<int>();
                for (int i = 0; i < 2; i++)
                {
                    int scoreColumn = column++;
                    scores.Add(scoreColumn);
                    utility.AddChild(new ScriptedLeafNode(table, scoreColumn), _ => table.ManagedScore(scoreColumn));
                }

                var direct = new Selector<TestBlackboard, string>();
                direct.AddChild(Branch("basic_melee", threat));
                direct.AddChild(Branch("weapon", threat));
                int directScore = column++;
                scores.Add(directScore);
                utility.AddChild(Note($"character.combat.direct.{threat}", direct), _ => table.ManagedScore(directScore));
                mapper.ScoreColumns[utility] = scores;
                return Note("combat." + threat, utility);
            }

            var root = new Selector<TestBlackboard, string>();
            root.AddChild(Combat("visible"));
            root.AddChild(Combat("damage"));
            root.AddChild(Note("idle", new ScriptedLeafNode(table, 15)));

            using var run = new ParityRun(Note("ZombieMeleeAI", root), mapper, table, registry, Schema(), new TestBlackboard(), Time.deltaTime);
            for (int tick = 0; tick < 200; tick++)
            {
                string difference = run.Tick();
                Assert.IsNull(difference, difference);
            }
        }

        private sealed class UnknownNode : Node<TestBlackboard, string>
        {
            public override Result Run() => Result.SUCCESS;
        }

        [Test]
        public void Importer_UnwrapsObservedProxies_AndRejectsWhatJobsCannotRun()
        {
            using var table = new ScriptTable(2, 1, 3);
            var mapper = new ScriptMapper();
            var observed = BehaviourTreeDebugInstrumenter.Wrap<TestBlackboard, string>(
                new Sequence<TestBlackboard, string> { Childs = { new ScriptedLeafNode(table, 0) } });
            var indices = new Dictionary<object, int>();
            var definition = BtManagedTreeImporter.Import(observed, mapper, indices);
            Assert.AreEqual(BtNodeKind.Sequence, definition.Kind);
            Assert.AreEqual(BtNodeKind.Leaf, definition.Children[0].Kind);
            Assert.AreEqual(2, indices.Count);

            Assert.Throws<BtCompileException>(() => BtManagedTreeImporter.Import(new UnknownNode(), mapper));
            var proxy = new ProxyDecorator<TestBlackboard, string>((_, __, result) => result) { Child = new ScriptedLeafNode(table, 0) };
            Assert.Throws<BtCompileException>(() => BtManagedTreeImporter.Import(proxy, mapper));
        }
    }
}
