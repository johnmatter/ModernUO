namespace Server.Engines.Pathing.Cache;

public readonly struct StaticWalkabilityResult
{
    public readonly byte Mask;
    public readonly sbyte DestZ_N;
    public readonly sbyte DestZ_NE;
    public readonly sbyte DestZ_E;
    public readonly sbyte DestZ_SE;
    public readonly sbyte DestZ_S;
    public readonly sbyte DestZ_SW;
    public readonly sbyte DestZ_W;
    public readonly sbyte DestZ_NW;

    public StaticWalkabilityResult(
        byte mask,
        sbyte destZN, sbyte destZNE, sbyte destZE, sbyte destZSE,
        sbyte destZS, sbyte destZSW, sbyte destZW, sbyte destZNW
    )
    {
        Mask = mask;
        DestZ_N = destZN;
        DestZ_NE = destZNE;
        DestZ_E = destZE;
        DestZ_SE = destZSE;
        DestZ_S = destZS;
        DestZ_SW = destZSW;
        DestZ_W = destZW;
        DestZ_NW = destZNW;
    }

    public bool IsWalkable(Direction d) => (Mask & (1 << (int)d)) != 0;

    public sbyte GetDestZ(Direction d) => d switch
    {
        Direction.North => DestZ_N,
        Direction.Right => DestZ_NE,
        Direction.East  => DestZ_E,
        Direction.Down  => DestZ_SE,
        Direction.South => DestZ_S,
        Direction.Left  => DestZ_SW,
        Direction.West  => DestZ_W,
        Direction.Up    => DestZ_NW,
        _ => 0
    };
}
