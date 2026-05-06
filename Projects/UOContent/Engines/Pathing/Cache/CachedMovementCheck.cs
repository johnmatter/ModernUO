using Server.Mobiles;

namespace Server.Engines.Pathing.Cache;

/// <summary>
/// Outcome of a CachedMovementCheck.TryCheck call.
/// </summary>
public enum CheckHitKind : byte
{
    Hit = 0,                 // cache provided the answer (whether walkable or blocked)
    Fallthrough = 1,         // cache returned multi-Z or off-map; caller must use slow path
    NonDefaultWalker = 2,    // mobile has flags the cache doesn't model; caller must use slow path
}

/// <summary>
/// Default-walker fast path through StaticWalkabilityCache. Applies the creature
/// diagonal corner-cut rule at query time (one partner walkable suffices — the lenient
/// OR-rule). Partner cells share the source mask byte, so no neighbor-chunk lookup
/// is needed.
///
/// Routed to the slow path via <see cref="CheckHitKind.NonDefaultWalker"/>:
///   - non-GM Players (MovementImpl uses the strict AND-rule for diagonals; the cache
///     only models the OR-rule, so player movement MUST go through the slow path)
///   - BaseCreatures with CanSwim or CanFly — these capabilities change how static
///     tiles are interpreted (water becomes walkable, hover-over tiles activate),
///     and the cache models a single ground-walker answer per cell.
/// </summary>
public static class CachedMovementCheck
{
    public static bool TryCheck(
        Mobile m, Map map, Point3D loc, Direction d,
        out int newZ, out CheckHitKind hitKind
    )
    {
        newZ = 0;

        if (!IsDefaultWalker(m))
        {
            hitKind = CheckHitKind.NonDefaultWalker;
            return false;
        }

        var cache = StaticWalkabilityCache.Instance;
        var ok = cache.TryGetMask(
            map, loc.X, loc.Y, (sbyte)loc.Z,
            out var mask,
            out var dN, out var dNE, out var dE, out var dSE,
            out var dS, out var dSW, out var dW, out var dNW,
            out var cacheKind
        );

        if (cacheKind is CacheHitKind.Fallthrough_MultiZ
            or CacheHitKind.Fallthrough_OffMap
            or CacheHitKind.Fallthrough_SourceZMismatch)
        {
            hitKind = CheckHitKind.Fallthrough;
            return false;
        }

        var dIdx = (int)d & 0x7;
        var rawWalkable = (mask & (1 << dIdx)) != 0;
        if (!rawWalkable)
        {
            hitKind = CheckHitKind.Hit;
            return false;
        }

        // Diagonal corner-cut (creature rule): at least one cardinal partner of the SAME
        // source cell must be raw-walkable. Partners share the same mask byte — no
        // neighbor-chunk lookup required.
        if ((dIdx & 1) == 1)
        {
            var leftBit = 1 << ((dIdx - 1) & 0x7);
            var rightBit = 1 << ((dIdx + 1) & 0x7);
            if ((mask & leftBit) == 0 && (mask & rightBit) == 0)
            {
                hitKind = CheckHitKind.Hit;
                return false;
            }
        }

        newZ = dIdx switch
        {
            0 => dN,
            1 => dNE,
            2 => dE,
            3 => dSE,
            4 => dS,
            5 => dSW,
            6 => dW,
            7 => dNW,
            _ => 0
        };

        hitKind = CheckHitKind.Hit;
        return true;
    }

    private static bool IsDefaultWalker(Mobile m)
    {
        // Non-GM Players use the strict AND-rule for diagonal corner-cut (Movement.cs:144-162);
        // the cache only models the lenient creature OR-rule. Route them to the slow path
        // before consulting the cache so the fast-path's OR-answer never reaches a player.
        if (m.Player && m.AccessLevel < AccessLevel.GameMaster)
        {
            return false;
        }

        if (m is not BaseCreature bc)
        {
            // Plain Mobile or staff (GM+) — default walker for the cache's purposes.
            return true;
        }

        // CanOpenDoors and CanMoveOverObstacles ONLY affect item collisions in
        // MovementImpl.IsOk: door items (BaseDoor — Movement.cs:248) and movable
        // impassable items (Movement.cs:142). The static-tile loop (Movement.cs:224-238)
        // ignores both flags — static doors always block. Since the static walkability
        // cache is item-blind by design, those two capabilities can't cause cache
        // divergence on the static model. Only CanSwim and CanFly affect static-tile
        // interpretation (water tiles, hover-over tiles) and still need the slow path.
        return !bc.CanSwim && !bc.CanFly;
    }
}
