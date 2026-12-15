# Easy Toolkit Behaviour Tree Jobs

A Jobs and Burst runtime for `com.easytoolkit.behaviourtree`. Trees are compiled into a flat array shared by all agents.
Per-agent state lives in native memory, and one parallel job evaluates every due agent from the root with the same
semantics as the managed runtime. GameObjects stay the source of truth: a project adapter copies world data in and
applies intents and events after the job completes.

Assembly `Easy.BehaviourTree.Jobs` (namespace `Easy.BehaviourTree.Jobs`). Depends on `com.easytoolkit.behaviourtree`
(and through it `logging`), `com.unity.burst` and `com.unity.mathematics`. It does not need `com.unity.collections`.
List `behaviourtree`, `behaviourtree.jobs` and `logging` in the project manifest, all on the same tag.

## Pieces

| Type | Role |
| --- | --- |
| `BtNode`, `BtParam`, `BtScore` | Managed authoring definition (code or assets). Node kinds: `Sequence`, `Selector`, `Parallel`, `Utility`, `Condition`, `Success`, `Failure`, `Running`, `Repeat`, `Timeout`, `Note`, `ClearSlot`, `Leaf` |
| `BtManagedTreeImporter` | Converts a managed `INode` tree of package nodes; game nodes, condition rules and utility scores go through `IBtManagedNodeMapper` |
| `BtBlackboardSchema` | Typed 16-byte slots (`Bool`, `Int`, `Float`, `Float3`, `Handle`); keys become slot indices at compile time |
| `BtLeafRegistry` | Instance kernel table (no singleton). `Register(id, kind, function, scratchInts, reasons, parameterNames)` compiles Burst function pointers; rebuild it on load |
| `BtTreeCompiler` / `BtCompiledTree` | Validates and flattens a definition into preorder `BtNodeData`, a score table, a scratch layout, stable node ids and viewer metadata |
| `BtWorld` | Agents, blackboard, scratch, intents, events, time slicing, scheduling, watch and trace, hold, step, breakpoints, capture and restore |
| `BtLeafContext` | What a kernel sees: params, blackboard, node scratch, `World<T>()`, `Intent<T>()`, `Emit<T>()`, `Random`, time, `Explain(code, ...)` |
| `BtWorldDebugSource` | Shows a world in the `Window > Easy Toolkit > Behaviour Tree Debugger` window (Runtime sources mode) |

## Writing a kernel

```csharp
[BurstCompile]
public static class CombatKernels
{
    public const int NoThreat = 1;

    [BurstCompile]
    [AOT.MonoPInvokeCallback(typeof(BtLeafFunction))]
    public static int HasThreat(ref BtLeafContext ctx)
    {
        ref readonly var world = ref ctx.World<MyWorldSnapshot>();   // unmanaged struct of raw pointers
        bool visible = ctx.Param0 != 0;
        if (!world.HasThreat(ctx.AgentIndex, visible))
        {
            ctx.Explain(NoThreat);                                   // recorded only for watched agents
            return (int)BtStatus.Failed;
        }
        return (int)BtStatus.Success;
    }
}

registry.Register("Combat.HasThreat", BtKernelKind.Leaf, CombatKernels.HasThreat,
    reasons: new Dictionary<int, string> { { CombatKernels.NoThreat, "no live hostile in view" } });
```

Leaves return `(int)BtStatus`. Rules (`Condition`) return non-zero to pass. Scores (`Utility`) return the score.
Actions never touch the world: they write the intent slot or emit events, and they read the outcome back from the
world snapshot in later ticks.

## Frame loop

```csharp
world.SetWorldData(snapshot);                         // after the adapter gathered data
handle = world.Schedule(Time.timeAsDouble, Time.deltaTime);
// ... next frame:
world.Complete();                                     // then read world.Intent<T>(agent), world.Event<T>(agent, i),
                                                      // world.WasTicked(agent), world.LastStatus(agent)
```

Every other `BtWorld` call throws while a tick is scheduled. `Tick(time, dt)` does both steps at once.

Rules for the adapter:

- `BtWorld` is main-thread only, including `Schedule` and `Complete`.
- `SetWorldData` copies your struct, but the job safety system cannot see the memory its raw pointers point to. Keep that
  memory allocated, and do not write, resize or reallocate it between `Schedule` and `Complete`. The same applies to
  anything a kernel reads through `World<T>()`.
- Actions never call game code. They write `Intent<T>()` and return `Running` until the world snapshot reports the
  intent done or failed, which is one tick later at the earliest.

## Scheduling and time slicing

- `slice = hash(actorId) % N`. An agent is due when `frameIndex % N == slice`. `SetSliceCount(agent, N)` is set from
  the sim LOD tier.
- `Wake(agent)` makes it tick in the next frame whatever its slice (an event wake).
- `SetActive(agent, false)` stops ticking (Off, Dormant) and keeps the state.
- `BtTimeSlicing.SliceOf(actorId, N)` and `IsSliceDue(frame, slice, N)` are public, so other schedulers (a crowd) use the
  identical rule. `BtTimeSlicing.ActorId(string)` turns string actor ids into the 64-bit id (FNV-1a 64).
- `BtLeafContext.DeltaTime` is the time since this agent's previous tick; on its first tick it is the frame delta.
  `FrameDeltaTime` is the frame delta passed to `Schedule`.
- `BtWorldSettings.MaxTicksPerFrame` caps evaluations per frame. Agents over the cap carry over round-robin.

## Semantics and parity

The interpreter follows the managed runtime exactly. The tree is re-run from the root every tick, and `Sequence` and
`Selector` are stateless. `Parallel` counts successes and failures. `Utility` takes the first strictly highest score
and fails when every score is `int.MinValue` or it has no children. `Repeat` and `Timeout` keep their counter and timer
until `Stop`. `Stop(agent)` resets them along the root's decorator chain, as managed `Stop()` does.

`Timeout` is where the two runtimes can deliberately differ. The managed `TimeoutDecorator` subtracts
`Time.deltaTime` once per `Run`, so an agent that thinks at 5 Hz sees its timeout run about 12 times slow at 60 fps.
- `BtTimeoutClock.FrameDelta` (default) copies that behaviour exactly, for parity.
- `BtTimeoutClock.SinceLastTick` subtracts the real time since the agent's previous tick. That is correct elapsed time
  for sliced agents, but it no longer matches the managed runtime whenever an agent does not tick every frame.

Golden-trace parity tools are public:
- `BtManagedTreeImporter.Import(root, mapper, indices)` gives each managed node its compiled index.
- `BtManagedTraceRecorder<T, V>.Wrap(root, indices)` records the managed tree's visits.
- `BtParity.ReadVisits(world, agent, list)` reads a watched jobs agent's visits.
- `BtParity.Compare(managed, jobs, tree.NodeInfo)` returns null when they match, or the first difference.

Script the world's answers per tick, such as an intent status, so that both runtimes read the same input. Then compare
emitted intents yourself.

The package's own tests run random trees over every node kind (including scripted actions with intent status), and the
shape of a combat tree, through both runtimes. They compare every node result, the finish order and the intent on
every tick.

Stable node ids hash the full path from the root: the tree name, then each ancestor's note key (or its kind and child
index). A note key that is reused because a node asset is shared still gets a distinct id, and repeats under one
parent are numbered `#2`, `#3`.

## Debugging

- `world.Watch(agent)` turns on a trace ring for that agent (`TraceTicks`, default 256 ticks, plus `TraceRecords`).
  Each tick records the node results in finish order with reason codes and values, blackboard writes, emitted events
  and utility scores. Unwatched agents pay one branch per node.
- `SetHold`, `Step`, and `SetBreakpoint(agent, node, status)` ("hold when node X returns Y"). Breakpoints are checked
  on the main thread after `Complete`, never inside the job.
- `new BtWorldDebugSource(world, "Zombies", handle => gameObjectOf[handle])` registers the world with the debugger
  window. A component that implements `IBehaviourTreeDebugTarget` makes selecting its GameObject select its agent.
  Dispose the source with the world.

## Migration and determinism

`Capture(agent)` and `Restore(agent, snapshot)` copy plain structs: state, RNG, scratch, blackboard and intent. The
per-agent random stream is PCG32 seeded from the actor id. Agents only write their own data, so the results do not
depend on thread order.

## Measured (EasyToolkit tests, Unity 6000.4.4f1 Editor, Burst on)

40-node tree, 1000 agents, every agent every frame: 0.35 ms on a single thread, about 0.35 microseconds per agent
tick. The same with 23 workers takes 0.37 ms wall time, including the due list, scheduling and completion. Steady-state
ticks allocate no managed memory.

## Limits

- At most 4 int parameters per node; depth up to 64; up to 32767 nodes per tree.
- A custom `ProxyDecorator` lambda and game nodes without a mapping cannot run in jobs; the importer reports them.
- Running-node resumption and abort rules are not implemented, as in the managed runtime.
