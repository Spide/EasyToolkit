using System.Collections;
using NUnit.Framework;
using Unity.Burst;
using UnityEngine;
using UnityEngine.TestTools;

namespace Easy.BehaviourTree.Jobs.Tests
{
    [BurstCompile]
    public static class BtPlayModeKernels
    {
        [BurstCompile(CompileSynchronously = true)]
        [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
        public static int Running(ref BtLeafContext context) => (int)BtStatus.Running;
    }

    public class BtFramePlayModeTests
    {
        private sealed class Blackboard : IBlackboard<string>
        {
            public T GetVariable<T>(string key) => default;
            public void SetVariable(string key, object value) { }
        }

        private sealed class RunningLeaf : Node<Blackboard, string>
        {
            public override Result Run() => Result.RUNNING;
        }

        /// <summary>
        /// Real frames: the jobs Timeout with the frame-delta clock follows the managed TimeoutDecorator, using the
        /// schedule-at-end, complete-next-frame pattern (one frame of latency).
        /// </summary>
        [UnityTest]
        public IEnumerator Timeout_FollowsManagedRuntime_WithOneFrameLatency()
        {
            using var registry = new BtLeafRegistry();
            registry.Register("PlayMode.Running", BtKernelKind.Leaf, BtPlayModeKernels.Running);
            using var tree = BtTreeCompiler.Compile("timeout",
                BtNode.Timeout(0.2f, BtNode.Leaf("PlayMode.Running")), registry, new BtBlackboardSchema());
            using var world = new BtWorld(registry, BtWorldSettings.Default);
            var agent = world.Add(world.RegisterTree(tree), 1);

            var managed = new TimeoutDecorator<Blackboard, string>(0.2f) { Child = new RunningLeaf() };
            managed.Initialize(new Blackboard());

            Result? pendingManaged = null;
            int compared = 0, failedFrames = 0;
            for (int frame = 0; frame < 5000 && failedFrames < 3; frame++)
            {
                yield return null;
                if (world.IsScheduled)
                {
                    world.Complete();
                    Assert.AreEqual(pendingManaged, world.LastStatus(agent).ToResult(), $"frame {frame}");
                    compared++;
                    if (world.LastStatus(agent) == BtStatus.Failed)
                        failedFrames++;
                }

                pendingManaged = managed.Run();
                world.Schedule(Time.timeAsDouble, Time.deltaTime);
            }

            world.Complete();
            Assert.Greater(compared, 3);
            Assert.AreEqual(3, failedFrames, "The timeout expires in both runtimes on the same frame.");
        }
    }
}
