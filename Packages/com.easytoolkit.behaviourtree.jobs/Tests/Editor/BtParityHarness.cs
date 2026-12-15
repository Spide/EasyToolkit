using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace Easy.BehaviourTree.Jobs.Tests
{
    public sealed class TestBlackboard : IBlackboard<string>
    {
        public readonly Dictionary<string, object> Values = new Dictionary<string, object>();

        public T GetVariable<T>(string key) => Values.TryGetValue(key, out var value) && value is T typed ? typed : default;

        public void SetVariable(string key, object value)
        {
            if (value == null) Values.Remove(key);
            else Values[key] = value;
        }
    }

    /// <summary>Scripted results for both runtimes; the managed side reads the same arrays.</summary>
    public sealed unsafe class ScriptTable : IDisposable
    {
        private NativeArray<int> results;
        private NativeArray<int> scores;
        private NativeArray<int> intentStatus;

        public ScriptTable(int columns, int ticks, int seed)
        {
            Columns = Math.Max(1, columns);
            Ticks = Math.Max(1, ticks);
            var random = new Random(seed);
            results = new NativeArray<int>(Columns * Ticks, Allocator.Persistent);
            scores = new NativeArray<int>(Columns * Ticks, Allocator.Persistent);
            intentStatus = new NativeArray<int>(Columns * Ticks, Allocator.Persistent);
            for (int i = 0; i < results.Length; i++)
            {
                int statusRoll = random.Next(10);
                intentStatus[i] = statusRoll < 6 ? 0 : statusRoll < 8 ? 1 : 2;
                int roll = random.Next(100);
                results[i] = roll < 45 ? (int)BtStatus.Success : roll < 80 ? (int)BtStatus.Failed : (int)BtStatus.Running;
                int scoreRoll = random.Next(20);
                scores[i] = scoreRoll == 0 ? int.MinValue : random.Next(-3, 4);
            }
        }

        public int Columns { get; }
        public int Ticks { get; }
        /// <summary>Tick of the managed runtime (the jobs runtime uses the agent's tick count).</summary>
        public int ManagedTick { get; set; }

        public Result ManagedResult(int column) => ((BtStatus)results[(ManagedTick % Ticks) * Columns + column]).ToResult();
        public int ManagedScore(int column) => scores[(ManagedTick % Ticks) * Columns + column];

        public void Set(int tick, int column, BtStatus status) => results[(tick % Ticks) * Columns + column] = (int)status;
        /// <summary>Intent the managed action wrote last (what the adapter would apply).</summary>
        public TestIntent ManagedIntent;

        public int ManagedIntentStatus(int column) => intentStatus[(ManagedTick % Ticks) * Columns + column];
        public void SetIntentStatus(int tick, int column, int status) => intentStatus[(tick % Ticks) * Columns + column] = status;

        public void SetScore(int tick, int column, int score) => scores[(tick % Ticks) * Columns + column] = score;

        public ScriptWorld World => new ScriptWorld
        {
            Results = (int*)results.GetUnsafeReadOnlyPtr(),
            Scores = (int*)scores.GetUnsafeReadOnlyPtr(),
            IntentStatus = (int*)intentStatus.GetUnsafeReadOnlyPtr(),
            Columns = Columns,
            Ticks = Ticks,
        };

        public void Dispose()
        {
            if (results.IsCreated) results.Dispose();
            if (scores.IsCreated) scores.Dispose();
            if (intentStatus.IsCreated) intentStatus.Dispose();
        }
    }

    public sealed class ScriptedLeafNode : Node<TestBlackboard, string>
    {
        private readonly ScriptTable table;

        public ScriptedLeafNode(ScriptTable table, int column)
        {
            this.table = table;
            Column = column;
        }

        public int Column { get; }
        public override Result Run() => table.ManagedResult(Column);
    }

    /// <summary>Managed twin of the Test.Action kernel.</summary>
    public sealed class ScriptedActionNode : Node<TestBlackboard, string>
    {
        private readonly ScriptTable table;

        public ScriptedActionNode(ScriptTable table, int column)
        {
            this.table = table;
            Column = column;
        }

        public int Column { get; }

        public override Result Run()
        {
            int status = table.ManagedIntentStatus(Column);
            if (status == 1) return Result.SUCCESS;
            if (status == 2) return Result.FAILED;
            table.ManagedIntent = new TestIntent { Command = Column + 1, Target = new Unity.Mathematics.float3(table.ManagedTick, 0f, 0f) };
            return Result.RUNNING;
        }
    }

    /// <summary>Maps the scripted managed nodes, rules and scores to the test kernels.</summary>
    public sealed class ScriptMapper : IBtManagedNodeMapper
    {
        public readonly Dictionary<object, int> RuleColumns = new Dictionary<object, int>();
        public readonly Dictionary<object, List<int>> ScoreColumns = new Dictionary<object, List<int>>();

        public bool TryMapNode(object node, out BtNode mapped)
        {
            if (node is ScriptedLeafNode leaf)
            {
                mapped = BtNode.Leaf(BtTestKernels.Scripted, leaf.Column);
                return true;
            }

            if (node is ScriptedActionNode action)
            {
                mapped = BtNode.Leaf(BtTestKernels.Action, action.Column);
                return true;
            }

            mapped = null;
            return false;
        }

        public bool TryMapRule(object conditionDecorator, out string ruleKernelId, out BtParam[] parameters)
        {
            ruleKernelId = BtTestKernels.ScriptedRule;
            parameters = new BtParam[] { RuleColumns[conditionDecorator] };
            return true;
        }

        public bool TryMapScore(object utilitySelector, int childIndex, out BtScore score)
        {
            score = new BtScore(BtTestKernels.ScriptedScore, ScoreColumns[utilitySelector][childIndex]);
            return true;
        }
    }

    /// <summary>
    /// Runs one managed tree and its compiled twin tick by tick (public BtParity tools) and compares the finish-order
    /// trace and the emitted intent of every tick.
    /// </summary>
    public sealed class ParityRun : IDisposable
    {
        private readonly BtManagedTraceRecorder<TestBlackboard, string> recorder = new BtManagedTraceRecorder<TestBlackboard, string>();
        private readonly List<BtNodeVisit> jobsVisits = new List<BtNodeVisit>();
        private readonly INode<TestBlackboard, string> managedRoot;

        public ParityRun(
            INode<TestBlackboard, string> root,
            ScriptMapper mapper,
            ScriptTable table,
            BtLeafRegistry registry,
            BtBlackboardSchema schema,
            TestBlackboard blackboard,
            float deltaTime)
        {
            Table = table;
            DeltaTime = deltaTime;
            root.Initialize(blackboard);
            var indices = new Dictionary<object, int>();
            Definition = BtManagedTreeImporter.Import(root, mapper, indices);
            Tree = BtTreeCompiler.Compile("parity", Definition, registry, schema);
            managedRoot = recorder.Wrap(root, indices);

            var settings = BtWorldSettings.Default;
            settings.Capacity = 4;
            settings.MaxScratch = Math.Max(1, Tree.ScratchSize);
            settings.MaxBlackboardSlots = Math.Max(1, schema.Count);
            settings.TraceRecords = 1 << 16;
            World = new BtWorld(registry, settings);
            World.SetWorldData(table.World);
            Agent = World.Add(World.RegisterTree(Tree), 42);
            World.Watch(Agent);
        }

        public ScriptTable Table { get; }
        public float DeltaTime { get; }
        public BtNode Definition { get; }
        public BtCompiledTree Tree { get; }
        public BtWorld World { get; }
        public BtAgentHandle Agent { get; }
        public int LastVisitCount => recorder.Visits.Count;

        /// <summary>Ticks both runtimes once; returns null when equal, else a description of the first difference.</summary>
        public string Tick()
        {
            recorder.Clear();
            var managedResult = managedRoot.Run();
            Table.ManagedTick++;

            World.Tick(Table.ManagedTick, DeltaTime);
            BtParity.ReadVisits(World, Agent, jobsVisits);
            int tick = Table.ManagedTick - 1;

            if (World.LastStatus(Agent).ToResult() != managedResult)
                return $"tick {tick}: root managed {managedResult}, jobs {World.LastStatus(Agent)}";

            string difference = BtParity.Compare(recorder.Visits, jobsVisits, Tree.NodeInfo);
            if (difference != null)
                return $"tick {tick}: {difference}";

            var intent = World.Intent<TestIntent>(Agent);
            if (intent.Command != Table.ManagedIntent.Command || !intent.Target.Equals(Table.ManagedIntent.Target))
                return $"tick {tick}: intent managed {Table.ManagedIntent.Command}@{Table.ManagedIntent.Target}, jobs {intent.Command}@{intent.Target}";

            return null;
        }

        public void Stop()
        {
            managedRoot.Stop();
            World.Stop(Agent);
        }

        public void Dispose()
        {
            World.Dispose();
            Tree.Dispose();
        }
    }

    /// <summary>Random managed trees over all package node kinds.</summary>
    public sealed class RandomTreeBuilder
    {
        private readonly Random random;
        private readonly ScriptTable table;
        private readonly ScriptMapper mapper;
        private readonly float deltaTime;
        private int nextColumn;

        public RandomTreeBuilder(int seed, ScriptTable table, ScriptMapper mapper, float deltaTime)
        {
            random = new Random(seed);
            this.table = table;
            this.mapper = mapper;
            this.deltaTime = deltaTime;
        }

        private int Column() => nextColumn++ % table.Columns;

        public INode<TestBlackboard, string> Build(int depth)
        {
            int roll = depth <= 0 ? (random.Next(4) == 0 ? 15 : 0) : random.Next(16);
            switch (roll)
            {
                case 0:
                case 1:
                case 2:
                    return new ScriptedLeafNode(table, Column());
                case 3:
                case 4:
                    return Composite(new Sequence<TestBlackboard, string>(), depth);
                case 5:
                case 6:
                    return Composite(new Selector<TestBlackboard, string>(), depth);
                case 7:
                    return Composite(new Parallel<TestBlackboard, string>(), depth);
                case 8:
                {
                    var utility = new UtilitySelector<TestBlackboard, string>();
                    var columns = new List<int>();
                    int count = random.Next(0, 4);
                    for (int i = 0; i < count; i++)
                    {
                        int column = Column();
                        columns.Add(column);
                        utility.AddChild(Build(depth - 1), _ => table.ManagedScore(column));
                    }

                    mapper.ScoreColumns[utility] = columns;
                    return utility;
                }
                case 9:
                {
                    int column = Column();
                    var condition = new ConditionDecorator<TestBlackboard, string>(_ => table.ManagedResult(column) == Result.SUCCESS)
                    {
                        Child = Build(depth - 1),
                    };
                    mapper.RuleColumns[condition] = column;
                    return condition;
                }
                case 10:
                {
                    int pick = random.Next(3);
                    DecoratorNode<TestBlackboard, string> decorator = pick == 0
                        ? new SuccessDecorator<TestBlackboard, string>()
                        : pick == 1
                            ? new FailureDecorator<TestBlackboard, string>()
                            : new RunningDecorator<TestBlackboard, string>();
                    decorator.Child = Build(depth - 1);
                    return decorator;
                }
                case 11:
                    return new RepeatDecorator<TestBlackboard, string>(random.Next(-1, 4)) { Child = Build(depth - 1) };
                case 12:
                    return new TimeoutDecorator<TestBlackboard, string>(deltaTime * random.Next(0, 6)) { Child = Build(depth - 1) };
                case 13:
                    return new NoteProxy<TestBlackboard, string>("note." + random.Next(1000), "Note", null) { Child = Build(depth - 1) };
                case 14:
                    return new RemoveVariable<TestBlackboard, string>("Target");
                case 15:
                    return new ScriptedActionNode(table, Column());
                default:
                    return new ScriptedLeafNode(table, Column());
            }
        }

        private INode<TestBlackboard, string> Composite(CompositeNode<TestBlackboard, string> composite, int depth)
        {
            int count = random.Next(0, 5);
            for (int i = 0; i < count; i++)
                composite.AddChild(Build(depth - 1));
            return composite;
        }
    }
}
