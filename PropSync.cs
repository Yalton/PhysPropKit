#nullable enable
using System;
using Godot;

namespace PhysPropKit;

/// <summary>
/// Client-side smoothing for a host-simulated body: eases the local transform toward the last
/// snapshot instead of teleporting to it.
/// </summary>
/// <remarks>
/// A prop replicated at 20 Hz and drawn at 144 Hz will visibly step if you assign the snapshot
/// directly. Easing costs a little positional accuracy — which nobody can see — and buys smooth
/// motion, which everybody can.
/// </remarks>
public sealed class SnapshotInterpolator
{
    /// <summary>Creates one. The first kit object in a process prints the liveness marker.</summary>
    public SnapshotInterpolator() => KitLive.Announce();

    private Vector3 _targetPosition;
    private Quaternion _targetRotation = Quaternion.Identity;
    private Vector3 _targetVelocity;
    private bool _primed;

    /// <summary>
    /// How fast the local transform converges. Higher is tighter and steppier; the source used
    /// 15, which at 60 fps closes about a quarter of the gap per frame.
    /// </summary>
    public float Sharpness { get; set; } = 15f;

    public Vector3 TargetPosition => _targetPosition;
    public Quaternion TargetRotation => _targetRotation;
    public Vector3 TargetVelocity => _targetVelocity;

    /// <summary>True once a snapshot has arrived. Before that there is nothing to ease toward.</summary>
    public bool HasSnapshot => _primed;

    /// <summary>Records an incoming snapshot.</summary>
    public void Receive(Vector3 position, Quaternion rotation, Vector3 velocity)
    {
        _targetPosition = position;
        _targetRotation = rotation.Normalized();
        _targetVelocity = velocity;
        _primed = true;
    }

    /// <summary>
    /// Seeds the target from the body's current transform, so the first frame does not ease in
    /// from the origin. Call in `_Ready`.
    /// </summary>
    public void Prime(Vector3 position, Quaternion rotation)
    {
        _targetPosition = position;
        _targetRotation = rotation.Normalized();
        _targetVelocity = Vector3.Zero;
        _primed = true;
    }

    /// <summary>
    /// Advances one frame toward the last snapshot. Returns the transform to apply; when no
    /// snapshot has arrived, returns the inputs unchanged.
    /// </summary>
    public (Vector3 Position, Quaternion Rotation) Advance(
        double delta, Vector3 currentPosition, Quaternion currentRotation)
    {
        if (!_primed) return (currentPosition, currentRotation);

        var weight = Mathf.Min((float)delta * Sharpness, 1f);
        return (currentPosition.Lerp(_targetPosition, weight),
                currentRotation.Normalized().Slerp(_targetRotation, weight));
    }

    public void Reset()
    {
        _targetPosition = Vector3.Zero;
        _targetRotation = Quaternion.Identity;
        _targetVelocity = Vector3.Zero;
        _primed = false;
    }
}

/// <summary>Fixed-rate send clock for snapshots.</summary>
/// <remarks>
/// Separate from the interpolator because the two live on opposite sides of the wire: the
/// server decides when to send, the client decides how to smooth what arrives.
/// </remarks>
public sealed class SnapshotClock
{
    private double _accumulator;

    public SnapshotClock(double hz = 20.0)
    {
        KitLive.Announce();
        Hz = hz;
    }

    /// <summary>Snapshots per second. Values at or below zero send every tick.</summary>
    public double Hz { get; set; }

    /// <summary>
    /// True on the ticks a snapshot is due, and consumes the interval when it fires.
    /// </summary>
    /// <remarks>
    /// The accumulator is reset rather than decremented, matching the source. That drops the
    /// remainder, so the real rate is slightly under <see cref="Hz"/> — which is fine for
    /// presentation traffic and avoids bursts after a frame spike.
    /// </remarks>
    public bool Due(double delta)
    {
        if (Hz <= 0) return true;
        _accumulator += delta;
        if (_accumulator < 1.0 / Hz) return false;
        _accumulator = 0;
        return true;
    }

    public void Reset() => _accumulator = 0;
}

/// <summary>
/// The carry force that holds a grabbed body at a target point.
/// </summary>
/// <remarks>
/// Velocity-based rather than positional: assigning the position directly makes a held body
/// pass through walls and shove other bodies infinitely hard. Driving the velocity lets the
/// physics engine keep resolving collisions while it is carried.
/// </remarks>
public static class HoldSpring
{
    // The first use of any kit type prints the liveness marker.
    static HoldSpring() => KitLive.Announce();

    /// <summary>Linear velocity that moves a body toward <paramref name="desired"/>.</summary>
    /// <param name="strength">
    /// Higher tracks the hold point more tightly. The source used 12, which feels responsive
    /// without letting a heavy prop be dragged through geometry.
    /// </param>
    public static Vector3 Velocity(Vector3 desired, Vector3 current, float strength = 12f) =>
        (desired - current) * strength;

    /// <summary>
    /// Damps spin while carried. Without this a prop grabbed mid-tumble keeps spinning in the
    /// holder's hands forever, since nothing else is slowing it.
    /// </summary>
    public static Vector3 DampAngular(Vector3 angularVelocity, float retain = 0.8f) =>
        angularVelocity * Mathf.Clamp(retain, 0f, 1f);
}

/// <summary>
/// Keeps the pre-impact velocity of a body so collision handlers can read what actually hit,
/// rather than what bounced off.
/// </summary>
/// <remarks>
/// <b>This is the reason the module exists.</b> Godot flushes collision signals at the START of
/// a physics frame, reporting the PREVIOUS step's contacts — by which time the body's
/// <c>LinearVelocity</c> is already the post-bounce value. The source measured a 14 m/s throw
/// reading 6.67 m/s inside the handler, which quarters the kinetic energy and therefore the
/// impact damage.
/// <para>
/// Sample at the END of <c>_PhysicsProcess</c>, after your own movement code and before the
/// engine steps, so the value survives into the next frame's contact reports.
/// </para>
/// </remarks>
public sealed class ImpactVelocitySampler
{
    /// <summary>Creates one. The first kit object in a process prints the liveness marker.</summary>
    public ImpactVelocitySampler() => KitLive.Announce();

    private Vector3 _beforeStep;

    /// <summary>Call at the end of every <c>_PhysicsProcess</c>.</summary>
    public void Sample(Vector3 linearVelocity) => _beforeStep = linearVelocity;

    /// <summary>The last sampled pre-step velocity.</summary>
    public Vector3 BeforeStep => _beforeStep;

    /// <summary>
    /// The velocity a collision handler should use: whichever of the pre-step sample and the
    /// current velocity is larger. Taking the larger rather than always the sample keeps a body
    /// that accelerated into the contact honest too.
    /// </summary>
    public Vector3 ImpactVelocity(Vector3 currentVelocity) =>
        _beforeStep.LengthSquared() > currentVelocity.LengthSquared() ? _beforeStep : currentVelocity;

    /// <summary>Relative impact velocity against a moving target.</summary>
    public Vector3 RelativeTo(Vector3 currentVelocity, Vector3 otherVelocity) =>
        ImpactVelocity(currentVelocity) - otherVelocity;

    public void Reset() => _beforeStep = Vector3.Zero;
}

/// <summary>Cone-based target selection for grabbing at a distance.</summary>
public static class AimAssist
{
    // The first use of any kit type prints the liveness marker.
    static AimAssist() => KitLive.Announce();

    /// <summary>
    /// Whether a candidate is inside the grab cone.
    /// </summary>
    /// <param name="halfAngleRad">Cone half-angle. The source used ~0.26 rad (15°).</param>
    /// <param name="maxDistance">Beyond this, nothing is grabbable however well aimed.</param>
    public static bool InCone(
        Vector3 origin, Vector3 aimDirection, Vector3 candidate,
        float halfAngleRad = 0.26f, float maxDistance = 25f)
    {
        var offset = candidate - origin;
        var distance = offset.Length();
        if (distance > maxDistance) return false;

        // A candidate at the origin has no direction to compare; treat it as in-cone rather
        // than normalising a zero vector into NaN.
        if (distance <= 0.0001f) return true;

        var aim = aimDirection.LengthSquared() <= 0.0001f ? Vector3.Forward : aimDirection.Normalized();
        var cosAngle = aim.Dot(offset / distance);
        return cosAngle >= MathF.Cos(Mathf.Clamp(halfAngleRad, 0f, MathF.PI));
    }

    /// <summary>
    /// How good a candidate is, for picking the best of several: smaller is better, combining
    /// angle and distance so a slightly off-axis close prop beats a perfectly aimed distant one.
    /// Returns <see cref="float.MaxValue"/> for anything outside the cone.
    /// </summary>
    public static float Score(
        Vector3 origin, Vector3 aimDirection, Vector3 candidate,
        float halfAngleRad = 0.26f, float maxDistance = 25f)
    {
        if (!InCone(origin, aimDirection, candidate, halfAngleRad, maxDistance)) return float.MaxValue;

        var offset = candidate - origin;
        var distance = offset.Length();
        if (distance <= 0.0001f) return 0f;

        var aim = aimDirection.LengthSquared() <= 0.0001f ? Vector3.Forward : aimDirection.Normalized();
        var angle = MathF.Acos(Mathf.Clamp(aim.Dot(offset / distance), -1f, 1f));
        return angle * maxDistance + distance;
    }
}
