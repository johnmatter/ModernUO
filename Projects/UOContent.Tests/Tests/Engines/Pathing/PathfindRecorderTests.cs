using System.IO;
using Server;
using Server.Engines.Pathing;
using Xunit;

namespace UOContent.Tests.Engines.Pathing;

public class PathfindRecorderTests
{
    [Fact]
    public void RecordIfEnabled_Disabled_DoesNothing()
    {
        var path = Path.GetTempFileName();
        File.Delete(path);

        try
        {
            PathfindRecorder.ConfigureForTest(enabled: false, outputPath: path);
            PathfindRecorder.RecordIfEnabled(
                mapId: 1,
                start: new Point3D(1, 2, 3),
                goal: new Point3D(4, 5, 6),
                canSwim: false,
                canFly: false,
                canOpenDoors: false,
                canMoveOverObstacles: false
            );
            PathfindRecorder.Flush();

            Assert.False(File.Exists(path));
        }
        finally
        {
            PathfindRecorder.ConfigureForTest(enabled: false, outputPath: null);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void RecordIfEnabled_Enabled_AppendsJsonlLine()
    {
        var path = Path.GetTempFileName();
        File.Delete(path);

        try
        {
            PathfindRecorder.ConfigureForTest(enabled: true, outputPath: path);
            PathfindRecorder.RecordIfEnabled(
                mapId: 1,
                start: new Point3D(1, 2, 3),
                goal: new Point3D(4, 5, 6),
                canSwim: true,
                canFly: false,
                canOpenDoors: true,
                canMoveOverObstacles: false
            );
            PathfindRecorder.Flush();

            Assert.True(File.Exists(path));
            var contents = File.ReadAllText(path);
            Assert.Contains("\"MapId\":1", contents);
            Assert.Contains("\"StartX\":1", contents);
            Assert.Contains("\"GoalX\":4", contents);
            Assert.Contains("\"CanSwim\":true", contents);
            Assert.Contains("\"CanOpenDoors\":true", contents);
            Assert.EndsWith("\n", contents);
        }
        finally
        {
            PathfindRecorder.ConfigureForTest(enabled: false, outputPath: null);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void RecordIfEnabled_MultipleCalls_AppendsMultipleLines()
    {
        var path = Path.GetTempFileName();
        File.Delete(path);

        try
        {
            PathfindRecorder.ConfigureForTest(enabled: true, outputPath: path);
            for (var i = 0; i < 5; i++)
            {
                PathfindRecorder.RecordIfEnabled(
                    mapId: 1,
                    start: new Point3D(i, i, 0),
                    goal: new Point3D(i + 1, i + 1, 0),
                    canSwim: false,
                    canFly: false,
                    canOpenDoors: false,
                    canMoveOverObstacles: false
                );
            }
            PathfindRecorder.Flush();

            var lines = File.ReadAllLines(path);
            Assert.Equal(5, lines.Length);
        }
        finally
        {
            PathfindRecorder.ConfigureForTest(enabled: false, outputPath: null);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
