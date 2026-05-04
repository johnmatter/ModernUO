using Server.Commands;
using Server.Engines.Pathing;

namespace Server.Commands;

public static class PathRecordCommand
{
    public static void Configure()
    {
        CommandSystem.Register("PathRecord", AccessLevel.Administrator, PathRecord_OnCommand);
    }

    [Usage("PathRecord <on|off|status>")]
    [Description("Controls the pathfinding recorder. on/off toggles capture; status reports current state.")]
    private static void PathRecord_OnCommand(CommandEventArgs e)
    {
        if (e.Length != 1)
        {
            e.Mobile.SendMessage("Usage: PathRecord <on|off|status>");
            return;
        }

        var arg = e.GetString(0).ToLowerInvariant();

        switch (arg)
        {
            case "on":
                {
                    PathfindRecorder.SetEnabled(true);
                    e.Mobile.SendMessage($"Pathfind recording enabled. Output: {PathfindRecorder.OutputPath}");
                    break;
                }
            case "off":
                {
                    PathfindRecorder.SetEnabled(false);
                    PathfindRecorder.Flush();
                    e.Mobile.SendMessage("Pathfind recording disabled and flushed.");
                    break;
                }
            case "status":
                {
                    e.Mobile.SendMessage(
                        PathfindRecorder.Enabled
                            ? $"Recording ON. Output: {PathfindRecorder.OutputPath}"
                            : "Recording OFF."
                    );
                    break;
                }
            default:
                {
                    e.Mobile.SendMessage("Usage: PathRecord <on|off|status>");
                    break;
                }
        }
    }
}
