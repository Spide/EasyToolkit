using System.Collections.Generic;
using Unity.Burst;
using Unity.Mathematics;

namespace Easy.BehaviourTree.Jobs.Tests
{
    /// <summary>Scripted results shared by the managed and the jobs runtime: table[tick % ticks, id].</summary>
    public unsafe struct ScriptWorld
    {
        public int* Results;
        public int* Scores;
        /// <summary>Scripted world answer to the intent of an action column: 0 pending, 1 done, 2 failed.</summary>
        public int* IntentStatus;
        public int Columns;
        public int Ticks;
    }

    public struct TestIntent
    {
        public float3 Target;
        public int Command;
    }

    public struct TestEvent
    {
        public int Code;
        public int Value;
    }

    public static class TestReasons
    {
        public const int ScriptedFailure = 7;
        public const int TooFar = 3;
    }

    [BurstCompile]
    public static unsafe class BtTestKernels
    {
        public const string Scripted = "Test.Scripted";
        public const string ScriptedRule = "Test.ScriptedRule";
        public const string ScriptedScore = "Test.ScriptedScore";
        public const string Constant = "Test.Constant";
        public const string CountUp = "Test.CountUp";
        public const string WriteOutputs = "Test.WriteOutputs";
        public const string RandomToSlot = "Test.RandomToSlot";
        public const string DistanceCheck = "Test.DistanceCheck";
        public const string ConstantScore = "Test.ConstantScore";
        public const string Action = "Test.Action";

        public static BtLeafRegistry CreateRegistry()
        {
            var registry = new BtLeafRegistry();
            registry.Register(Scripted, BtKernelKind.Leaf, ScriptedLeaf,
                reasons: new Dictionary<int, string> { { TestReasons.ScriptedFailure, "scripted failure of column {0}" } },
                parameterNames: "column");
            registry.Register(ScriptedRule, BtKernelKind.Rule, ScriptedRuleKernel);
            registry.Register(ScriptedScore, BtKernelKind.Score, ScriptedScoreKernel);
            registry.Register(Constant, BtKernelKind.Leaf, ConstantLeaf);
            registry.Register(Action, BtKernelKind.Leaf, ActionLeaf);
            registry.Register(ConstantScore, BtKernelKind.Score, ConstantScoreKernel);
            registry.Register(CountUp, BtKernelKind.Leaf, CountUpLeaf, scratchInts: 1);
            registry.Register(WriteOutputs, BtKernelKind.Leaf, WriteOutputsLeaf);
            registry.Register(RandomToSlot, BtKernelKind.Leaf, RandomToSlotLeaf);
            registry.Register(DistanceCheck, BtKernelKind.Leaf, DistanceCheckLeaf,
                reasons: new Dictionary<int, string> { { TestReasons.TooFar, "too far: {0:0.0} m, limit {1:0.0} m" } });
            return registry;
        }

        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int ScriptedLeaf(ref BtLeafContext context)
        {
            ref ScriptWorld world = ref context.World<ScriptWorld>();
            int row = (int)(context.TickIndex % (uint)world.Ticks);
            int result = world.Results[row * world.Columns + context.Param0];
            if (result == (int)BtStatus.Failed)
                context.Explain(TestReasons.ScriptedFailure, context.Param0);
            return result;
        }

        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int ScriptedRuleKernel(ref BtLeafContext context)
        {
            ref ScriptWorld world = ref context.World<ScriptWorld>();
            int row = (int)(context.TickIndex % (uint)world.Ticks);
            return world.Results[row * world.Columns + context.Param0] == (int)BtStatus.Success ? 1 : 0;
        }

        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int ScriptedScoreKernel(ref BtLeafContext context)
        {
            ref ScriptWorld world = ref context.World<ScriptWorld>();
            int row = (int)(context.TickIndex % (uint)world.Ticks);
            return world.Scores[row * world.Columns + context.Param0];
        }

        /// <summary>
        /// An action: while the world reports its intent pending it (re)writes the intent and runs; then it succeeds or
        /// fails with the world's answer. The world never gets called from the job.
        /// </summary>
        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int ActionLeaf(ref BtLeafContext context)
        {
            ref ScriptWorld world = ref context.World<ScriptWorld>();
            int row = (int)(context.TickIndex % (uint)world.Ticks);
            int status = world.IntentStatus[row * world.Columns + context.Param0];
            if (status == 1)
                return (int)BtStatus.Success;
            if (status == 2)
                return (int)BtStatus.Failed;

            ref TestIntent intent = ref context.Intent<TestIntent>();
            intent.Command = context.Param0 + 1;
            intent.Target = new float3(context.TickIndex, 0f, 0f);
            return (int)BtStatus.Running;
        }

        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int ConstantLeaf(ref BtLeafContext context) => context.Param0;

        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int ConstantScoreKernel(ref BtLeafContext context) => context.Param0;

        /// <summary>Running until it was called Param0 times, then Success (scratch keeps the count).</summary>
        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int CountUpLeaf(ref BtLeafContext context)
        {
            int count = context.GetScratch(0) + 1;
            context.SetScratch(0, count);
            return count >= context.Param0 ? (int)BtStatus.Success : (int)BtStatus.Running;
        }

        /// <summary>Writes slot Param0 = tick, sets the intent and emits one event.</summary>
        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int WriteOutputsLeaf(ref BtLeafContext context)
        {
            context.SetInt(context.Param0, (int)context.TickIndex + 1);
            ref TestIntent intent = ref context.Intent<TestIntent>();
            intent.Command = context.Param1;
            intent.Target = new float3(context.AgentIndex, 0f, 1f);
            context.Emit(new TestEvent { Code = context.Param1, Value = context.AgentIndex });
            return (int)BtStatus.Success;
        }

        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int RandomToSlotLeaf(ref BtLeafContext context)
        {
            context.SetInt(context.Param0, context.Random.NextInt(0, 1000000));
            return (int)BtStatus.Success;
        }

        /// <summary>Fails with a reason when the float slot Param0 is above the limit in Param1 (float).</summary>
        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int DistanceCheckLeaf(ref BtLeafContext context)
        {
            float distance = context.GetFloat(context.Param0);
            float limit = context.ParamFloat(1);
            if (distance > limit)
            {
                context.Explain(TestReasons.TooFar, distance, limit);
                return (int)BtStatus.Failed;
            }

            return (int)BtStatus.Success;
        }
    }
}
