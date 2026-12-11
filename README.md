# PhysPropKit (Godot C# addon)

Host-authoritative physics props for Godot 4 / C#: snapshot interpolation, the
carry spring, a one-at-a-time hold registry, a spawn budget that recycles rather
than refuses, cone aim-assist for grabbing — and the pre-impact velocity sampler
that stops thrown objects hitting for a quarter of what they should.

Dependency-free — only `using Godot` and `System`.

## Files

| File | Role |
|------|------|
| `PropSync.cs` | `SnapshotInterpolator`, `SnapshotClock`, `HoldSpring`, `ImpactVelocitySampler`, `AimAssist`. |
| `HoldRegistry.cs` | `HoldRegistry<T>` (who holds what) and `PropBudget<T>` (the spawn cap). |
| `KitLive.cs` | Prints the `[PhysPropKit] live` marker once per process. |

No `Log.cs`: the only output is the one-time liveness marker.

## Install

```bash
git submodule add git@repo.billbert.co:artifactory/PhysPropKit.git addons/PhysPropKit
```

Submodule only: do not copy or edit the kit's files. If you already committed the
folder inline, `git rm -r --cached addons/PhysPropKit` first; `git submodule add`
refuses a path that is already in the index.

## Wiring

No autoload and no setup step. The server keeps one `HoldRegistry` of who holds
which prop; each networked prop smooths the snapshots it receives:

```csharp
using Godot;
using PhysPropKit;

public partial class Prop : RigidBody3D
{
    public static readonly HoldRegistry<RigidBody3D> Holds = new();   // prints "[PhysPropKit] live" once

    private readonly SnapshotInterpolator _interp = new();

    public override void _Ready() =>
        _interp.Prime(GlobalPosition, GlobalBasis.GetRotationQuaternion());

    public void OnSnapshot(Vector3 position, Quaternion rotation, Vector3 velocity) =>
        _interp.Receive(position, rotation, velocity);

    public override void _PhysicsProcess(double delta)
    {
        if (Multiplayer.IsServer()) return;
        var (p, r) = _interp.Advance(delta, GlobalPosition, GlobalBasis.GetRotationQuaternion());
        GlobalPosition = p;
        GlobalBasis = new Basis(r);
    }

    public bool Grab(long peerId) => Holds.TryGrab(peerId, this, out _);
}
```

Running the game prints `[PhysPropKit] live` once, on the first use of any kit
type.

## Scope

These are the **decisions**, not a `RigidBody3D` subclass. Both source
implementations were nodes bound to their own player, enemy and session types, and
neither would move. What survives is the maths and the bookkeeping — attach it to
whatever your prop actually is.

## API

On the prop, client side:

```csharp
public override void _Ready() =>
    _interp.Prime(GlobalPosition, GlobalBasis.GetRotationQuaternion());

public override void _PhysicsProcess(double delta)
{
    if (!IsServer)
    {
        var (p, r) = _interp.Advance(delta, GlobalPosition, GlobalBasis.GetRotationQuaternion());
        GlobalPosition = p;
        GlobalBasis = new Basis(r);
        return;
    }

    if (HeldByPeer != 0)
    {
        LinearVelocity  = HoldSpring.Velocity(holder.HoldPosition, GlobalPosition);
        AngularVelocity = HoldSpring.DampAngular(AngularVelocity);
    }

    if (_clock.Due(delta))
        Rpc(nameof(ReceiveSnapshot), GlobalPosition,
            GlobalBasis.GetRotationQuaternion(), LinearVelocity);

    // LAST. See below — this line is the point of the module.
    _sampler.Sample(LinearVelocity);
}

private void OnBodyEntered(Node body) =>
    target.ApplyImpact((float)Mass, _sampler.RelativeTo(LinearVelocity, target.Velocity));
```

Server side, in your manager:

```csharp
if (_holds.TryGrab(peerId, prop, out var released))
{
    if (released is not null) RestoreGravity(released);
    DisableGravity(prop);
}

// On disconnect — not optional, see below.
Multiplayer.PeerDisconnected += id =>
{
    if (_holds.ReleaseAllHeldBy(id, out var dropped)) RestoreGravity(dropped!);
};

// Spawning under a cap.
if (_budget.TrySpawn(p => p.IsAtRest && !_holds.IsHeld(p), out var recycle))
{
    if (recycle is not null) Despawn(recycle);
    _budget.Register(Spawn(), (long)Time.GetTicksMsec());
}
```

## Design notes

**The pre-impact velocity sampler is why this module exists.** Godot flushes
collision signals at the **start** of a physics frame, reporting the **previous**
step's contacts — by which time `LinearVelocity` is already the post-bounce value.
The source measured a 14 m/s throw reading **6.67 m/s** inside the handler. Since
impact damage goes as velocity squared, that quarters it. Sample at the end of
`_PhysicsProcess`, after your movement code and before the engine steps, and the
handler sees what actually hit.

`ImpactVelocity` returns whichever of the sample and the current velocity is
larger, so a body that *accelerated* into the contact is not under-reported either.

**The carry force is velocity-based, not positional.** Assigning position directly
makes a held prop pass through walls and shove other bodies infinitely hard.
Driving the velocity lets the engine keep resolving collisions while it is carried.

**A peer holds at most one thing, enforced in the registry.** Not at each grab
site — getting it wrong there leaves a prop marked held by someone who is holding
something else, and nothing ever releases it.

**Grabbing a held prop is refused, not stolen.** Two players spamming grab over one
prop is worse than one of them losing the race.

**Release on disconnect, or props hang in the air forever.** A prop held by a dead
peer id keeps gravity off and refuses every future grab, because the registry
thinks someone has it. `ReleaseAllHeldBy` exists for that one handler, and the
source shipped this bug before fixing it.

**The spawn cap recycles rather than refuses.** A hard cap makes the world feel
broken once it fills — you throw something and nothing happens. Taking the oldest
prop nobody is looking at keeps the cap invisible, and refuses only when every
prop is genuinely still in play. You supply the "recyclable" test, since only you
know what at-rest means.

**Interpolation costs accuracy nobody can see.** A prop replicated at 20 Hz and
drawn at 144 Hz steps visibly if you assign the snapshot directly.

## Porting caveats

Unifies two implementations: `BrutalArena/Scripts/Interaction/NetworkPhysicsObject.cs`
(identical in `3DMultiplayerTemplate`) and
`TerryLingers/scripts/managers/PhysicsPropManager.cs` — about 900 lines together.

| Source | What it contributed |
|---|---|
| BrutalArena | Snapshot interpolation and send rate, the carry spring, the pre-impact sampler, single-hold, gravity-off-while-held. |
| TerryLingers | The spawn cap with oldest-at-rest recycling, the held-by registry, disconnect cleanup, cone aim-assist. |

- **Both node classes were left behind.** `NetworkPhysicsObject` is a
  `RigidBody3D` naming `NetworkPlayer`, `NetworkEnemy` and `CombatLayers`;
  `PhysicsPropManager` is a `NetworkedManagerBase` naming a prop registry, a scene
  binding, a HUD overlay and its own RPC alias convention.
- **All RPC plumbing was left behind.** Snapshot and held-state replication is
  four lines of `[Rpc]` against your own method names.
- **Late-joiner sync was left behind.** `SyncStateTo` is a pair of `RpcId` calls;
  what it sends is `SnapshotInterpolator`'s inputs, which are here.
- **Throw speed was dropped.** BrutalArena's `ThrowSpeed = 14f` is one game's feel
  constant, not a rule.
- **`ContactMonitor` / `MaxContactsReported` setup was left behind** — engine
  configuration on a node this module does not own. You still need it, or the
  contact signals the sampler serves never fire.
- **The HUD overlay and `[Conditional("DEBUG")]` prop counter were left behind.**
  `PropBudget.Count` and `.Live` give you the numbers.
- **`AimAssist.Score` is new.** Both sources found *a* target in the cone; scoring
  lets you pick the best of several, weighting angle against distance so a slightly
  off-axis close prop beats a perfectly aimed distant one.
- **`PropBudget` takes a recyclability predicate.** The source hardcoded "at rest",
  which needs its own physics types.

## Provenance

Extracted from two projects, catalogued as C4 — a row `CATALOG.md` had at rank 24
knowing only about the BrutalArena half. Reading both together is what produced
the split between the per-prop maths and the server-side bookkeeping; neither
source had all of it.
