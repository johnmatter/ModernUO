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
/// diagonal corner-cut rule at query time (raw mask bits are ANDed against partner-cell
/// masks of the SAME source cell — partner cells live in the same chunk).
///
/// Mobiles with CanSwim, CanFly, CanOpenDoors, CanMoveOverObstacles, or non-default
/// behavior are routed to the slow path via NonDefaultWalker. Plan 2C will add overlays
/// for these capabilities.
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

        if (cacheKind is CacheHitKind.Fallthrough_MultiZ or CacheHitKind.Fallthrough_OffMap)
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
        if (m is not BaseCreature bc)
        {
            // Plain Mobile or PlayerMobile — default walker for the cache's purposes
            // (we don't path players, but a Mobile with no swim/fly/door is fine).
            return true;
        }

        return !bc.CanSwim
            && !bc.CanFly
            && !bc.CanOpenDoors
            && !bc.CanMoveOverObstacles;
    }
}
