#nullable enable
using System;
using System.Collections.Generic;

namespace PhysPropKit;

/// <summary>
/// Who is holding what, with the one-at-a-time rule enforced.
/// </summary>
/// <typeparam name="T">However you identify a prop — a node, a path, an id.</typeparam>
/// <remarks>
/// Server-side bookkeeping. The registry decides; the caller applies the physics.
/// <para>
/// The invariant worth having in one place: <b>a peer holds at most one thing.</b> Enforced by
/// the registry rather than by each grab site, because getting it wrong leaves a prop marked
/// held by someone who is holding something else, and nothing ever releases it.
/// </para>
/// </remarks>
public sealed class HoldRegistry<T> where T : notnull
{
    /// <summary>Creates an empty registry. The first kit object in a process prints the liveness marker.</summary>
    public HoldRegistry() => KitLive.Announce();

    private readonly Dictionary<T, long> _holderOf = new();
    private readonly Dictionary<long, T> _heldBy = new();

    /// <summary>Peer holding this prop, or 0 for nobody.</summary>
    public long HolderOf(T prop) => _holderOf.GetValueOrDefault(prop);

    /// <summary>What this peer is holding, if anything.</summary>
    public bool TryGetHeld(long peerId, out T? prop)
    {
        if (_heldBy.TryGetValue(peerId, out var held)) { prop = held; return true; }
        prop = default;
        return false;
    }

    public bool IsHeld(T prop) => _holderOf.ContainsKey(prop);

    public int HeldCount => _holderOf.Count;

    /// <summary>
    /// Grabs a prop for a peer, releasing whatever they were already holding.
    /// </summary>
    /// <param name="released">
    /// What they dropped to take this, if anything — the caller must restore its gravity.
    /// </param>
    /// <returns>
    /// False when the prop is already held by someone else. Grabbing is refused rather than
    /// stolen: two players fighting over one prop by spamming grab is worse than one of them
    /// simply losing the race.
    /// </returns>
    public bool TryGrab(long peerId, T prop, out T? released)
    {
        released = default;
        if (peerId == 0) return false;

        var currentHolder = HolderOf(prop);
        if (currentHolder == peerId) return false;      // already theirs
        if (currentHolder != 0) return false;           // someone else's

        if (_heldBy.TryGetValue(peerId, out var previous))
        {
            released = previous;
            _holderOf.Remove(previous);
        }

        _holderOf[prop] = peerId;
        _heldBy[peerId] = prop;
        return true;
    }

    /// <summary>Releases a prop. Returns the peer who was holding it, or 0.</summary>
    public long Release(T prop)
    {
        if (!_holderOf.TryGetValue(prop, out var peerId)) return 0;
        _holderOf.Remove(prop);
        _heldBy.Remove(peerId);
        return peerId;
    }

    /// <summary>
    /// Releases whatever a peer is holding. Returns what was dropped, if anything.
    /// </summary>
    /// <remarks>
    /// <b>Call this on disconnect.</b> Otherwise a prop stays marked held by a dead peer id
    /// forever: its gravity stays off, it hangs in the air, and every future grab is refused
    /// because the registry thinks someone has it.
    /// </remarks>
    public bool ReleaseAllHeldBy(long peerId, out T? dropped)
    {
        if (!_heldBy.TryGetValue(peerId, out var prop)) { dropped = default; return false; }
        _heldBy.Remove(peerId);
        _holderOf.Remove(prop);
        dropped = prop;
        return true;
    }

    /// <summary>Forgets a prop entirely — call when it despawns.</summary>
    public void Forget(T prop) => Release(prop);

    public void Clear()
    {
        _holderOf.Clear();
        _heldBy.Clear();
    }
}

/// <summary>
/// A spawn cap that prefers replacing a settled prop over refusing a new one.
/// </summary>
/// <typeparam name="T">However you identify a prop.</typeparam>
/// <remarks>
/// A hard cap that simply refuses makes the world feel broken once it fills: the player
/// throws something and nothing happens. Recycling the oldest prop nobody is looking at keeps
/// the cap invisible, and only refuses when every prop is genuinely still in play.
/// </remarks>
public sealed class PropBudget<T> where T : notnull
{
    private readonly List<(T Prop, long SpawnedAtMsec)> _live = new();

    public PropBudget(int capacity = 40)
    {
        KitLive.Announce();
        Capacity = Math.Max(1, capacity);
    }

    public int Capacity { get; }
    public int Count => _live.Count;
    public bool IsFull => _live.Count >= Capacity;

    /// <summary>
    /// Decides what to do about spawning a new prop.
    /// </summary>
    /// <param name="isRecyclable">
    /// Whether a live prop may be taken — typically "at rest and not held". A prop still
    /// flying, or in someone's hands, is doing its job.
    /// </param>
    /// <param name="recycle">The prop to despawn first, if any.</param>
    /// <returns>False when the budget is full and nothing is recyclable.</returns>
    public bool TrySpawn(Func<T, bool> isRecyclable, out T? recycle)
    {
        recycle = default;
        if (isRecyclable is null) throw new ArgumentNullException(nameof(isRecyclable));
        if (!IsFull) return true;

        // Oldest first, so the prop most likely to have been forgotten goes.
        for (var i = 0; i < _live.Count; i++)
        {
            if (!isRecyclable(_live[i].Prop)) continue;
            recycle = _live[i].Prop;
            return true;
        }

        return false;
    }

    /// <summary>Records a spawned prop. <paramref name="nowMsec"/> orders recycling.</summary>
    public void Register(T prop, long nowMsec)
    {
        Remove(prop);
        _live.Add((prop, nowMsec));
        // Keep oldest-first so TrySpawn can scan in order.
        _live.Sort((a, b) => a.SpawnedAtMsec.CompareTo(b.SpawnedAtMsec));
    }

    public bool Remove(T prop)
    {
        for (var i = 0; i < _live.Count; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(_live[i].Prop, prop)) continue;
            _live.RemoveAt(i);
            return true;
        }
        return false;
    }

    public IReadOnlyList<T> Live
    {
        get
        {
            var props = new List<T>(_live.Count);
            foreach (var entry in _live) props.Add(entry.Prop);
            return props;
        }
    }

    public void Clear() => _live.Clear();
}
