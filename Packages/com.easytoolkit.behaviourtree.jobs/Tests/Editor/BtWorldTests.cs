using System;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Unity.Mathematics;
using Debug = UnityEngine.Debug;

namespace Easy.BehaviourTree.Jobs.Tests
{
    public class BtWorldTests
    {
        private BtLeafRegistry registry;
        private BtBlackboardSchema schema;
        private readonly List<IDisposable> disposables = new List<IDisposable>();

        [SetUp]
        public void SetUp()
        {
            registry = BtTestKernels.CreateRegistry();
            schema = new BtBlackboardSchema();
            schema.Add("Counter", BtValueType.Int);
            schema.Add("Distance", BtValueType.Float);
            schema.Add("Target", BtValueType.Handle);
            schema.Add("Roll", BtValueType.Int);
        }

        [TearDown]
        public void TearDown()
        {
            for (int i = disposables.Count - 1; i >= 0; i--)
                disposables[i].Dispose();
            disposables.Clear();
            registry.Dispose();
        }

        private T Track<T>(T disposable) where T : IDisposable
        {
            disposables.Add(disposable);
            return disposable;
        }

        private BtCompiledTree Compile(BtNode root) => Track(BtTreeCompiler.Compile("test", root, registry, schema));

        private BtWorld World(int capacity = 16, int maxTicks = 0)
        {
            var settings = BtWorldSettings.Default;
            settings.Capacity = capacity;
            settings.MaxTicksPerFrame = maxTicks;
            settings.IntentSize = 32;
            settings.EventSize = 8;
            return Track(new BtWorld(registry, settings));
        }

        // Compiler ------------------------------------------------------------------------------------

        [Test]
        public void Compiler_ProducesFlatPreorderWithSubtreeEnds()
        {
            var tree = Compile(BtNode.Sequence(
                BtNode.Leaf(BtTestKernels.Constant, 0),
                BtNode.Note("n", "Note", null, BtNode.Selector(BtNode.Leaf(BtTestKernels.Constant, 2))),
                BtNode.Leaf(BtTestKernels.Constant, 0)));

            // 0 Sequence, 1 Leaf, 2 Note, 3 Selector, 4 Leaf, 5 Leaf
            Assert.AreEqual(6, tree.NodeCount);
            Assert.AreEqual(BtNodeKind.Sequence, tree.Nodes[0].Kind);
            Assert.AreEqual(3, tree.Nodes[0].ChildCount);
            Assert.AreEqual(6, tree.Nodes[0].End);
            Assert.AreEqual(2, tree.Nodes[1].End);
            Assert.AreEqual(BtNodeKind.Note, tree.Nodes[2].Kind);
            Assert.AreEqual(5, tree.Nodes[2].End);
            Assert.AreEqual(4, tree.MaxDepth);
            Assert.AreEqual(2, tree.FindByKey("n"));
            Assert.AreEqual(2, tree.NodeInfo[3].Parent);
            CollectionAssert.AreEqual(new[] { 1, 2, 5 }, tree.NodeInfo[0].Children);
            Assert.AreNotEqual(tree.NodeInfo[1].StableId, tree.NodeInfo[5].StableId);
        }

        [Test]
        public void Compiler_StableIdsSurviveRebuild()
        {
            BtNode Build() => BtNode.Note("root", "Root", null, BtNode.Selector(BtNode.Note("a", "A", null, BtNode.Leaf(BtTestKernels.Constant, 0))));
            var first = Compile(Build());
            var second = Compile(Build());
            for (int i = 0; i < first.NodeCount; i++)
                Assert.AreEqual(first.NodeInfo[i].StableId, second.NodeInfo[i].StableId);
        }

        [Test]
        public void Compiler_SharedNoteKeys_GetDistinctIdsFromTheirTreePath()
        {
            BtNode Shared() => BtNode.Note("shared.threat", "Threat", null, BtNode.Leaf(BtTestKernels.Constant, 0));
            var tree = Compile(BtNode.Selector(
                BtNode.Note("a", "A", null, BtNode.Sequence(Shared(), Shared())),
                BtNode.Note("b", "B", null, BtNode.Sequence(Shared()))));
            var ids = new HashSet<uint>();
            for (int i = 0; i < tree.NodeCount; i++)
                Assert.IsTrue(ids.Add(tree.NodeInfo[i].StableId), $"Duplicate id at {tree.NodeInfo[i].Path}");
            Assert.AreEqual("test/Selector[0]/a/Sequence[0]/shared.threat#2", tree.NodeInfo[5].Path);
        }

        [Test]
        public void Compiler_RejectsUnknownKernelsWrongKindsMissingKeysAndDepth()
        {
            Assert.Throws<BtCompileException>(() => Compile(BtNode.Leaf("Nope")));
            Assert.Throws<BtCompileException>(() => Compile(BtNode.Leaf(BtTestKernels.ScriptedScore)));
            Assert.Throws<BtCompileException>(() => Compile(BtNode.Condition(BtTestKernels.Constant, BtNode.Leaf(BtTestKernels.Constant))));
            Assert.Throws<BtCompileException>(() => Compile(BtNode.Leaf(BtTestKernels.DistanceCheck, BtParam.Slot("Missing"))));
            Assert.Throws<BtCompileException>(() => Compile(BtNode.ClearSlot("Missing")));

            var deep = BtNode.Leaf(BtTestKernels.Constant, 0);
            for (int i = 0; i < BtTreeCompiler.MaxDepthLimit; i++)
                deep = BtNode.Success(deep);
            Assert.Throws<BtCompileException>(() => Compile(deep));
        }

        [Test]
        public void Registry_RejectsDuplicateIds()
        {
            Assert.Throws<InvalidOperationException>(() =>
                registry.Register(BtTestKernels.Constant, BtKernelKind.Leaf, BtTestKernels.ConstantLeaf));
        }

        [Test]
        public void World_RejectsTreesThatDoNotFit()
        {
            var settings = BtWorldSettings.Default;
            settings.MaxBlackboardSlots = 2;
            var world = Track(new BtWorld(registry, settings));
            Assert.Throws<ArgumentException>(() => world.RegisterTree(Compile(BtNode.Leaf(BtTestKernels.Constant, 0))));
        }

        // Blackboard, intents, events, scratch ---------------------------------------------------------

        [Test]
        public void Kernels_ReadAndWriteBlackboardIntentsEventsAndScratch()
        {
            var tree = Compile(BtNode.Sequence(
                BtNode.Leaf(BtTestKernels.WriteOutputs, BtParam.Slot("Counter"), 9),
                BtNode.Leaf(BtTestKernels.DistanceCheck, BtParam.Slot("Distance"), 5f),
                BtNode.Leaf(BtTestKernels.CountUp, 3)));
            var world = World();
            var agent = world.Add(world.RegisterTree(tree), 7);

            world.SetFloat(agent, schema.SlotOf("Distance"), 2f);
            world.Tick(0.0, 0.1f);
            Assert.AreEqual(BtStatus.Running, world.LastStatus(agent));
            Assert.AreEqual(1, world.GetInt(agent, schema.SlotOf("Counter")));
            Assert.AreEqual(9, world.Intent<TestIntent>(agent).Command);
            Assert.AreEqual(1, world.EventCount(agent));
            Assert.AreEqual(9, world.Event<TestEvent>(agent, 0).Code);

            world.Tick(0.1, 0.1f);
            Assert.AreEqual(BtStatus.Running, world.LastStatus(agent));
            world.Tick(0.2, 0.1f);
            Assert.AreEqual(BtStatus.Success, world.LastStatus(agent), "CountUp keeps its count in scratch between ticks.");
            Assert.AreEqual(3, world.GetInt(agent, schema.SlotOf("Counter")));

            world.SetFloat(agent, schema.SlotOf("Distance"), 9f);
            world.Tick(0.3, 0.1f);
            Assert.AreEqual(BtStatus.Failed, world.LastStatus(agent));
        }

        [Test]
        public void ClearSlot_ZeroesTheSlot()
        {
            var tree = Compile(BtNode.ClearSlot("Target"));
            var world = World();
            var agent = world.Add(world.RegisterTree(tree), 1);
            world.SetHandle(agent, schema.SlotOf("Target"), new BtAgentHandle(3, 2));
            world.Tick(0, 0.1f);
            Assert.IsTrue(world.GetHandle(agent, schema.SlotOf("Target")).IsNull);
            Assert.AreEqual(BtStatus.Success, world.LastStatus(agent));
        }

        [Test]
        public void EventsAreClearedEveryFrame()
        {
            var tree = Compile(BtNode.Leaf(BtTestKernels.WriteOutputs, BtParam.Slot("Counter"), 1));
            var world = World();
            var agent = world.Add(world.RegisterTree(tree), 1, sliceCount: 2);
            int ticked = 0;
            for (int frame = 0; frame < 4; frame++)
            {
                world.Tick(frame, 0.1f);
                Assert.AreEqual(world.WasTicked(agent) ? 1 : 0, world.EventCount(agent));
                ticked += world.WasTicked(agent) ? 1 : 0;
            }

            Assert.AreEqual(2, ticked);
        }

        [Test]
        public void RandomStreamIsSeededFromActorId()
        {
            var tree = Compile(BtNode.Leaf(BtTestKernels.RandomToSlot, BtParam.Slot("Roll")));
            var world = World();
            int treeIndex = world.RegisterTree(tree);
            var a = world.Add(treeIndex, 100);
            var b = world.Add(treeIndex, 100);
            var c = world.Add(treeIndex, 101);
            world.Tick(0, 0.1f);
            int roll = schema.SlotOf("Roll");
            Assert.AreEqual(world.GetInt(a, roll), world.GetInt(b, roll));
            Assert.AreNotEqual(world.GetInt(a, roll), world.GetInt(c, roll));
        }

        // Scheduling ---------------------------------------------------------------------------------

        [Test]
        public void TimeSlicing_EachAgentTicksOncePerNFrames_WakeBypasses_InactiveNever()
        {
            var tree = Compile(BtNode.Leaf(BtTestKernels.Constant, 0));
            var world = World(capacity: 64);
            int treeIndex = world.RegisterTree(tree);
            var agents = new List<BtAgentHandle>();
            for (int i = 0; i < 40; i++)
                agents.Add(world.Add(treeIndex, (ulong)(1000 + i * 31), sliceCount: 4));
            var inactive = agents[0];
            world.SetActive(inactive, false);

            var counts = new int[agents.Count];
            for (int frame = 0; frame < 8; frame++)
            {
                world.Tick(frame, 0.016f);
                Assert.LessOrEqual(world.LastTickCount, 40);
                for (int i = 0; i < agents.Count; i++)
                    counts[i] += world.WasTicked(agents[i]) ? 1 : 0;
            }

            Assert.AreEqual(0, counts[0], "Inactive agents never tick.");
            for (int i = 1; i < agents.Count; i++)
                Assert.AreEqual(2, counts[i], $"Agent {i} with N=4 ticks twice in 8 frames.");

            // Wake: an agent outside its slice ticks in the next frame.
            var sleeper = agents[1];
            int slice = BtTimeSlicing.SliceOf(world.ActorIdOf(sleeper), 4);
            Assert.AreEqual(slice, world.GetState(sleeper).Slice);
            long next = world.FrameIndex + 1;
            while (BtTimeSlicing.IsSliceDue(next, slice, 4)) next++;
            while (world.FrameIndex + 1 < next) world.Tick(0, 0.016f);
            world.Wake(sleeper);
            world.Tick(0, 0.016f);
            Assert.IsTrue(world.WasTicked(sleeper));
        }

        [Test]
        public void SliceRule_IsStableAndInRange()
        {
            for (ulong id = 0; id < 500; id++)
            {
                int slice = BtTimeSlicing.SliceOf(id * 2654435761UL, 7);
                Assert.That(slice, Is.InRange(0, 6));
                Assert.AreEqual(slice, BtTimeSlicing.SliceOf(id * 2654435761UL, 7));
            }

            Assert.AreEqual(0, BtTimeSlicing.SliceOf(12345, 1));
            Assert.IsTrue(BtTimeSlicing.IsSliceDue(9, 1, 4));
            Assert.IsFalse(BtTimeSlicing.IsSliceDue(10, 1, 4));
        }

        [Test]
        public void ActorIdFromString_IsStableAndDistinct()
        {
            Assert.AreEqual(BtTimeSlicing.ActorId("zombie-17"), BtTimeSlicing.ActorId("zombie-17"));
            Assert.AreNotEqual(BtTimeSlicing.ActorId("zombie-17"), BtTimeSlicing.ActorId("zombie-18"));
            // FNV-1a 64 reference value of "a" (UTF-16 code unit 0x61).
            Assert.AreEqual(0xAF63DC4C8601EC8CUL, BtTimeSlicing.ActorId("a"));
        }

        [Test]
        public void PerFrameCap_BoundsEvaluationsAndCarriesOverRoundRobin()
        {
            var tree = Compile(BtNode.Leaf(BtTestKernels.Constant, 0));
            var world = World(capacity: 32, maxTicks: 7);
            int treeIndex = world.RegisterTree(tree);
            var agents = new List<BtAgentHandle>();
            for (int i = 0; i < 20; i++)
                agents.Add(world.Add(treeIndex, (ulong)i));

            var counts = new int[agents.Count];
            for (int frame = 0; frame < 20; frame++)
            {
                world.Tick(frame, 0.016f);
                Assert.LessOrEqual(world.LastTickCount, 7);
                for (int i = 0; i < agents.Count; i++)
                    counts[i] += world.WasTicked(agents[i]) ? 1 : 0;
            }

            int min = int.MaxValue, max = 0;
            foreach (int count in counts)
            {
                min = Math.Min(min, count);
                max = Math.Max(max, count);
            }

            Assert.AreEqual(140, Sum(counts));
            Assert.LessOrEqual(max - min, 1, "Round robin keeps the cost fair.");
        }

        private static int Sum(int[] values)
        {
            int sum = 0;
            foreach (int value in values) sum += value;
            return sum;
        }

        [Test]
        public void RemovedHandlesBecomeInvalid_IndicesAreReused()
        {
            var tree = Compile(BtNode.Leaf(BtTestKernels.Constant, 0));
            var world = World();
            int treeIndex = world.RegisterTree(tree);
            var first = world.Add(treeIndex, 1);
            world.Remove(first);
            Assert.IsFalse(world.IsValid(first));
            var second = world.Add(treeIndex, 2);
            Assert.AreEqual(first.Index, second.Index);
            Assert.AreNotEqual(first.Generation, second.Generation);
            Assert.Throws<ArgumentException>(() => world.LastStatus(first));
        }

        [Test]
        public void MutatingWhileScheduled_Throws()
        {
            var tree = Compile(BtNode.Leaf(BtTestKernels.Constant, 0));
            var world = World();
            var agent = world.Add(world.RegisterTree(tree), 1);
            world.Schedule(0, 0.1f);
            Assert.Throws<InvalidOperationException>(() => world.SetInt(agent, 0, 1));
            world.Complete();
            world.SetInt(agent, 0, 1);
        }

        [Test]
        public void MultipleTreesShareOneWorld()
        {
            var success = Compile(BtNode.Leaf(BtTestKernels.Constant, (int)BtStatus.Success));
            var running = Compile(BtNode.Sequence(BtNode.Leaf(BtTestKernels.Constant, (int)BtStatus.Success), BtNode.Running(BtNode.Leaf(BtTestKernels.Constant, 2))));
            var world = World();
            var a = world.Add(world.RegisterTree(success), 1);
            var b = world.Add(world.RegisterTree(running), 2);
            world.Tick(0, 0.1f);
            Assert.AreEqual(BtStatus.Success, world.LastStatus(a));
            Assert.AreEqual(BtStatus.Running, world.LastStatus(b));
        }

        // Timeout clock ------------------------------------------------------------------------------

        [Test]
        public void Timeout_FailsAfterItsTime_AndStopResetsIt()
        {
            var tree = Compile(BtNode.Timeout(0.25f, BtNode.Leaf(BtTestKernels.Constant, (int)BtStatus.Running)));
            var world = World();
            var agent = world.Add(world.RegisterTree(tree), 1);
            world.Tick(0, 0.1f);
            Assert.AreEqual(BtStatus.Running, world.LastStatus(agent));
            world.Tick(0.1, 0.1f);
            Assert.AreEqual(BtStatus.Running, world.LastStatus(agent));
            world.Tick(0.2, 0.1f);
            Assert.AreEqual(BtStatus.Failed, world.LastStatus(agent));
            world.Tick(0.3, 0.1f);
            Assert.AreEqual(BtStatus.Failed, world.LastStatus(agent), "An expired timeout stays failed until Stop.");
            world.Stop(agent);
            world.Tick(0.4, 0.1f);
            Assert.AreEqual(BtStatus.Running, world.LastStatus(agent));
        }

        [Test]
        public void Timeout_SinceLastTickClock_UsesAgentTime()
        {
            var tree = Compile(BtNode.Timeout(1f, BtNode.Leaf(BtTestKernels.Constant, (int)BtStatus.Running)));
            var settings = BtWorldSettings.Default;
            settings.TimeoutClock = BtTimeoutClock.SinceLastTick;
            var world = Track(new BtWorld(registry, settings));
            var agent = world.Add(world.RegisterTree(tree), 1);
            world.Tick(10.0, 0.01f);
            world.Tick(10.6, 0.01f);
            Assert.AreEqual(BtStatus.Running, world.LastStatus(agent));
            world.Tick(11.2, 0.01f);
            Assert.AreEqual(BtStatus.Failed, world.LastStatus(agent));
        }

        // Trace, reasons, hold, breakpoints ----------------------------------------------------------

        [Test]
        public void WatchedAgent_TracesNodesInFinishOrderWithReasons_UnwatchedDoesNot()
        {
            var tree = Compile(BtNode.Selector(
                BtNode.Note("far", "Close Enough", null, BtNode.Leaf(BtTestKernels.DistanceCheck, BtParam.Slot("Distance"), 5f)),
                BtNode.Leaf(BtTestKernels.WriteOutputs, BtParam.Slot("Counter"), 4)));
            var world = World();
            int treeIndex = world.RegisterTree(tree);
            var watched = world.Add(treeIndex, 1);
            var other = world.Add(treeIndex, 2);
            world.SetFloat(watched, schema.SlotOf("Distance"), 12.5f);
            Assert.IsTrue(world.Watch(watched));
            world.Tick(0, 0.1f);

            var records = new List<BtTraceRecord>();
            Assert.IsTrue(world.TryGetTraceTick(watched, 0, out var tick, records));
            Assert.AreEqual(BtStatus.Success, tick.Status);
            var nodes = records.FindAll(r => r.Kind == BtTraceKind.Node);
            CollectionAssert.AreEqual(new[] { 2, 1, 3, 0 }, nodes.ConvertAll(r => (int)r.Index));
            Assert.AreEqual(TestReasons.TooFar, nodes[0].Reason);
            Assert.AreEqual("too far: 12.5 m, limit 5.0 m",
                registry.FormatReason(tree.NodeInfo[2].Kernel, nodes[0].Reason, nodes[0].ReasonValues));
            Assert.IsTrue(records.Exists(r => r.Kind == BtTraceKind.Blackboard && r.Index == schema.SlotOf("Counter")));
            Assert.IsTrue(records.Exists(r => r.Kind == BtTraceKind.Event));
            Assert.AreEqual(0, world.TraceTickCount(other));
        }

        [Test]
        public void TraceRing_KeepsTheConfiguredHistory()
        {
            var tree = Compile(BtNode.Sequence(BtNode.Leaf(BtTestKernels.Constant, 0), BtNode.Leaf(BtTestKernels.Constant, 0)));
            var settings = BtWorldSettings.Default;
            settings.TraceTicks = 16;
            settings.TraceRecords = 40;
            var world = Track(new BtWorld(registry, settings));
            var agent = world.Add(world.RegisterTree(tree), 1);
            world.Watch(agent);
            for (int i = 0; i < 50; i++)
                world.Tick(i, 0.1f);

            int count = world.TraceTickCount(agent);
            Assert.AreEqual(13, count, "40 records hold 13 whole ticks of 3 records.");
            Assert.IsTrue(world.TryGetTraceTick(agent, 0, out var latest, null));
            Assert.AreEqual(49, latest.Tick);
            Assert.IsTrue(world.TryGetTraceTick(agent, count - 1, out var oldest, null));
            Assert.AreEqual(49 - count + 1, oldest.Tick);
            Assert.IsFalse(world.TryGetTraceTick(agent, count, out _, null));
        }

        [Test]
        public void Breakpoint_HoldsTheAgent_StepTicksOnce_ResumeContinues()
        {
            var tree = Compile(BtNode.Leaf(BtTestKernels.DistanceCheck, BtParam.Slot("Distance"), 5f));
            var world = World();
            var agent = world.Add(world.RegisterTree(tree), 1);
            world.Watch(agent);
            world.SetBreakpoint(agent, 0, BtStatus.Failed);
            int hits = 0;
            world.BreakpointHit += (_, __) => hits++;

            world.Tick(0, 0.1f);
            Assert.IsFalse(world.IsHeld(agent));
            world.SetFloat(agent, schema.SlotOf("Distance"), 10f);
            world.Tick(1, 0.1f);
            Assert.IsTrue(world.IsHeld(agent));
            Assert.AreEqual(1, hits);

            uint ticks = world.TickCount(agent);
            world.Tick(2, 0.1f);
            Assert.AreEqual(ticks, world.TickCount(agent), "Held agents do not tick.");
            world.Step(agent);
            world.Tick(3, 0.1f);
            Assert.AreEqual(ticks + 1, world.TickCount(agent));
            world.Tick(4, 0.1f);
            Assert.AreEqual(ticks + 1, world.TickCount(agent));
            world.ClearBreakpoint(agent);
            world.SetHold(agent, false);
            world.Tick(5, 0.1f);
            Assert.AreEqual(ticks + 2, world.TickCount(agent));
        }

        // Capture and restore ------------------------------------------------------------------------

        [Test]
        public void CaptureRestore_ReproducesTheSameDecisions()
        {
            var tree = Compile(BtNode.Sequence(
                BtNode.Leaf(BtTestKernels.RandomToSlot, BtParam.Slot("Roll")),
                BtNode.Repeat(2, BtNode.Leaf(BtTestKernels.CountUp, 5)),
                BtNode.Leaf(BtTestKernels.WriteOutputs, BtParam.Slot("Counter"), 3)));
            var world = World();
            int treeIndex = world.RegisterTree(tree);
            var original = world.Add(treeIndex, 77);
            for (int i = 0; i < 3; i++)
                world.Tick(i, 0.1f);

            var snapshot = world.Capture(original);
            var copy = world.Add(treeIndex, 999);
            world.Restore(copy, snapshot);

            for (int i = 3; i < 12; i++)
            {
                world.Tick(i, 0.1f);
                Assert.AreEqual(world.LastStatus(original), world.LastStatus(copy));
                Assert.AreEqual(world.GetInt(original, schema.SlotOf("Roll")), world.GetInt(copy, schema.SlotOf("Roll")));
                Assert.AreEqual(world.GetInt(original, schema.SlotOf("Counter")), world.GetInt(copy, schema.SlotOf("Counter")));
            }
        }

        [Test]
        public void CaptureRestore_KeepsWakeAndCarryOverSoTheAgentIsDueTheSameWay()
        {
            var tree = Compile(BtNode.Leaf(BtTestKernels.Constant, 0));
            var world = World(capacity: 8, maxTicks: 1);
            int treeIndex = world.RegisterTree(tree);
            var first = world.Add(treeIndex, 1, sliceCount: 1);
            var carried = world.Add(treeIndex, 2, sliceCount: 1);
            world.Tick(0, 0.1f);
            Assert.IsTrue(world.WasTicked(first));
            Assert.IsFalse(world.WasTicked(carried), "Over the cap: carried over.");

            var woken = world.Add(treeIndex, 3, sliceCount: 64);
            world.Wake(woken);
            var carriedSnapshot = world.Capture(carried);
            var wokenSnapshot = world.Capture(woken);
            world.Remove(carried);
            world.Remove(woken);
            world.Remove(first);

            var restoredCarried = world.Add(treeIndex, 99, sliceCount: 1);
            world.Restore(restoredCarried, carriedSnapshot);
            var restoredWoken = world.Add(treeIndex, 98, sliceCount: 1);
            world.Restore(restoredWoken, wokenSnapshot);
            Assert.AreEqual(2UL, world.ActorIdOf(restoredCarried), "Identity (and so the slice) comes from the snapshot.");
            Assert.AreEqual(64, world.GetState(restoredWoken).SliceCount);

            var settings = world.Settings;
            int ticked = 0;
            for (int frame = 0; frame < 2; frame++)
            {
                world.Tick(1 + frame, 0.1f);
                ticked += (world.WasTicked(restoredCarried) ? 1 : 0) + (world.WasTicked(restoredWoken) ? 1 : 0);
            }

            Assert.AreEqual(2, ticked, "The carried-over and the woken agent each tick once in the next two frames.");
            Assert.AreEqual(1, settings.MaxTicksPerFrame);
        }

        [Test]
        public void Restore_FromAnotherHostClock_DoesNotProduceNegativeOrHugeDeltas()
        {
            var tree = Compile(BtNode.Timeout(1f, BtNode.Leaf(BtTestKernels.Constant, (int)BtStatus.Running)));
            var settings = BtWorldSettings.Default;
            settings.TimeoutClock = BtTimeoutClock.SinceLastTick;
            var oldHost = Track(new BtWorld(registry, settings));
            var original = oldHost.Add(oldHost.RegisterTree(tree), 5);
            oldHost.Tick(5000.0, 0.02f);
            var snapshot = oldHost.Capture(original);

            var newHost = Track(new BtWorld(registry, settings));
            var restored = newHost.Add(newHost.RegisterTree(tree), 5);
            newHost.Restore(restored, snapshot);
            newHost.Tick(3.0, 0.02f);
            Assert.AreEqual(BtStatus.Running, newHost.LastStatus(restored), "A clock from the future must not expire the timeout.");
            newHost.Tick(3.5, 0.02f);
            Assert.AreEqual(BtStatus.Running, newHost.LastStatus(restored));
            newHost.Tick(4.5, 0.02f);
            Assert.AreEqual(BtStatus.Failed, newHost.LastStatus(restored), "Real elapsed time on the new host still counts.");
        }

        // Debug source --------------------------------------------------------------------------------

        [Test]
        public void DebugSource_ExposesAgentsNodesHistoryReasonsAndBlackboard()
        {
            var tree = Compile(BtNode.Note("check", "Close Enough", "distance gate",
                BtNode.Leaf(BtTestKernels.DistanceCheck, BtParam.Slot("Distance"), 5f)));
            var world = World();
            var agent = world.Add(world.RegisterTree(tree), 5);
            using var source = new BtWorldDebugSource(world, "Test world");
            CollectionAssert.Contains(BehaviourTreeDebugSources.All, source);

            var agents = new List<BehaviourTreeDebugAgent>();
            source.GetAgents(agents);
            Assert.AreEqual(1, agents.Count);
            Assert.AreEqual(agent.Index, agents[0].Id);

            var nodes = new List<BehaviourTreeDebugNode>();
            source.GetNodes(agent.Index, nodes);
            Assert.AreEqual("Close Enough", nodes[0].Title);
            Assert.AreEqual(BtTestKernels.DistanceCheck, nodes[1].Title);

            Assert.IsTrue(source.SetWatched(agent.Index, true));
            world.SetFloat(agent, schema.SlotOf("Distance"), 8f);
            world.Tick(0, 0.1f);

            Assert.AreEqual(1, source.GetHistoryLength(agent.Index));
            var tick = new BehaviourTreeDebugTick();
            Assert.IsTrue(source.TryGetTick(agent.Index, 0, tick));
            Assert.AreEqual(Result.FAILED, tick.RootResult);
            Assert.AreEqual(2, tick.Results.Count);
            Assert.AreEqual("too far: 8.0 m, limit 5.0 m", tick.Results[0].Reason);

            var values = new List<BehaviourTreeDebugValue>();
            source.GetBlackboard(agent.Index, values);
            Assert.AreEqual("8", values.Find(v => v.Key == "Distance").Value);

            source.SetBreakpoint(agent.Index, 1, Result.FAILED);
            Assert.IsTrue(source.TryGetBreakpoint(agent.Index, out int node, out var result));
            Assert.AreEqual(1, node);
            Assert.AreEqual(Result.FAILED, result);

            source.Dispose();
            CollectionAssert.DoesNotContain(BehaviourTreeDebugSources.All, source);
        }

        // Allocation and throughput ---------------------------------------------------------------------

        private BtNode FortyNodeTree()
        {
            // 40 nodes: a note over a selector of 3 note-wrapped sequences of 5 note-wrapped distance checks,
            // then a note-wrapped counting leaf.
            var root = BtNode.Selector();
            for (int b = 0; b < 3; b++)
            {
                var sequence = BtNode.Sequence();
                for (int l = 0; l < 5; l++)
                    sequence.Add(BtNode.Note("b" + b + "l" + l, "Leaf", null,
                        BtNode.Leaf(BtTestKernels.DistanceCheck, BtParam.Slot("Distance"), 10f + l + b)));
                root.Add(BtNode.Note("branch" + b, "Branch", null, sequence));
            }

            root.Add(BtNode.Note("fallback", "Fallback", null, BtNode.Leaf(BtTestKernels.CountUp, 1000000)));
            return BtNode.Note("root", "Root", null, root);
        }

        [Test]
        public void SteadyStateTicks_DoNotAllocate()
        {
            var tree = Compile(FortyNodeTree());
            var world = World(capacity: 256);
            int treeIndex = world.RegisterTree(tree);
            for (int i = 0; i < 200; i++)
            {
                var agent = world.Add(treeIndex, (ulong)i, sliceCount: 1 + i % 3);
                world.SetFloat(agent, schema.SlotOf("Distance"), i % 20);
                if (i == 3) world.Watch(agent);
            }

            for (int i = 0; i < 10; i++)
                world.Tick(i, 0.016f);

            Assert.Greater(AllocationProbe.Measure(1, () => GC.KeepAlive(new byte[64])), 0, "Recorder positive control");
            int frame = 10;
            long allocations = AllocationProbe.Measure(100, () => world.Tick(frame++, 0.016f));
            Assert.AreEqual(0, allocations, "Schedule and Complete must not allocate after warm-up.");
        }

        private static double MeasureMs(BtWorld world, int frames)
        {
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < frames; i++)
                world.Tick(i, 0.016f);
            watch.Stop();
            return watch.Elapsed.TotalMilliseconds / frames;
        }

        [Test]
        public void Benchmark_FortyNodeTree_1000Agents()
        {
            var tree = Compile(FortyNodeTree());
            Assert.AreEqual(40, tree.NodeCount);
            var world = World(capacity: 1000);
            int treeIndex = world.RegisterTree(tree);
            for (int i = 0; i < 1000; i++)
            {
                var agent = world.Add(treeIndex, (ulong)i);
                world.SetFloat(agent, schema.SlotOf("Distance"), i % 20);
            }

            for (int i = 0; i < 5; i++)
                world.Tick(i, 0.016f);

            const int frames = 50;
            double msPerFrame = MeasureMs(world, frames);

            // Single thread: no workers, so the main thread runs every batch (cost per agent tick per thread).
            int workers = Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount;
            double singleThreadMs;
            try
            {
                Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount = 0;
                singleThreadMs = MeasureMs(world, frames);
            }
            finally
            {
                Unity.Jobs.LowLevel.Unsafe.JobsUtility.JobWorkerCount = workers;
            }

            Debug.Log($"[BT-JOBS benchmark] 40-node tree, 1000 agents, every agent every frame: {msPerFrame:0.000} ms per frame " +
                      $"with {workers} workers (wall, includes due list, schedule, complete); single thread {singleThreadMs:0.000} ms " +
                      $"= {singleThreadMs:0.000} us per agent tick per thread; burst={Unity.Burst.BurstCompiler.IsEnabled}");
            Assert.Less(msPerFrame, 50.0, "Sanity bound only; see the log for the measurement.");
        }
    }
}
