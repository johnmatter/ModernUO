#nullable enable
using System.IO;
using System.Text;
using Server.Logging;

namespace Server.Engines.Pathing;

public static class PathfindRecorder
{
    private static readonly ILogger _logger = LogFactory.GetLogger(typeof(PathfindRecorder));
    // StringBuilder (not ValueStringBuilder) is intentional: ref structs can't be static fields,
    // and a persistent buffer amortizes File.AppendAllText cost across FlushThreshold records.
    // Recorder is admin-toggled and not on the production hot path.
    private static readonly StringBuilder _buffer = new();
    private const int FlushThreshold = 64;
    private static int _bufferedCount;

    private static bool _enabled;
    private static string? _outputPath;

    public static bool Enabled => _enabled;
    public static string? OutputPath => _outputPath;

    public static void Configure()
    {
        _enabled = ServerConfiguration.GetOrUpdateSetting("pathfinding.recorder.enable", false);
        _outputPath = ServerConfiguration.GetOrUpdateSetting(
            "pathfinding.recorder.path",
            Path.Combine(Core.BaseDirectory, "pathfinds.jsonl")
        );
    }

    public static void ConfigureForTest(bool enabled, string? outputPath)
    {
        _enabled = enabled;
        _outputPath = outputPath;
        _buffer.Clear();
        _bufferedCount = 0;
    }

    public static void SetEnabled(bool enabled)
    {
        if (_enabled && !enabled)
        {
            Flush();
        }

        _enabled = enabled;
        ServerConfiguration.SetSetting("pathfinding.recorder.enable", enabled);
    }

    public static void RecordIfEnabled(
        int mapId,
        Point3D start,
        Point3D goal,
        bool canSwim,
        bool canFly,
        bool canOpenDoors,
        bool canMoveOverObstacles
    )
    {
        if (!_enabled || _outputPath == null)
        {
            return;
        }

        _buffer.Append("{\"Name\":\"recorded\",\"MapId\":").Append(mapId)
            .Append(",\"StartX\":").Append(start.X)
            .Append(",\"StartY\":").Append(start.Y)
            .Append(",\"StartZ\":").Append(start.Z)
            .Append(",\"GoalX\":").Append(goal.X)
            .Append(",\"GoalY\":").Append(goal.Y)
            .Append(",\"GoalZ\":").Append(goal.Z)
            .Append(",\"CanSwim\":").Append(canSwim ? "true" : "false")
            .Append(",\"CanFly\":").Append(canFly ? "true" : "false")
            .Append(",\"CanOpenDoors\":").Append(canOpenDoors ? "true" : "false")
            .Append(",\"CanMoveOverObstacles\":").Append(canMoveOverObstacles ? "true" : "false")
            .Append("}\n");

        _bufferedCount++;
        if (_bufferedCount >= FlushThreshold)
        {
            Flush();
        }
    }

    public static void Flush()
    {
        if (_outputPath == null || _buffer.Length == 0)
        {
            return;
        }

        try
        {
            File.AppendAllText(_outputPath, _buffer.ToString());
        }
        catch (IOException ex)
        {
            _logger.Warning(ex, "Failed to write pathfind recording to {Path}", _outputPath);
        }

        _buffer.Clear();
        _bufferedCount = 0;
    }
}
