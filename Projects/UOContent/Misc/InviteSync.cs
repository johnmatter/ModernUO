using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using Server.Accounting;
using Server.Json;
using Server.Logging;

namespace Server.Misc;

/// <summary>
/// Optional invite-roster bootstrapper. When <c>Configuration/invites.json</c>
/// exists at startup, each listed account that does not already exist is
/// created with the supplied password. Existing accounts are never modified,
/// so passwords cannot be overwritten by editing the roster file. Pairs with
/// <c>accountHandler.enableAutoAccountCreation = false</c> to lock a shard
/// down to a pre-approved set of usernames.
/// </summary>
public static class InviteSync
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(InviteSync));
    private const string _invitesConfigurationPath = "Configuration/invites.json";

    public static void Initialize()
    {
        var path = Path.Join(Core.BaseDirectory, _invitesConfigurationPath);

        if (!File.Exists(path))
        {
            return;
        }

        var roster = JsonConfig.Deserialize<InviteRoster>(path);
        if (roster?.Invites == null || roster.Invites.Count == 0)
        {
            return;
        }

        var added = 0;
        var skipped = 0;
        foreach (var entry in roster.Invites)
        {
            if (string.IsNullOrWhiteSpace(entry.Username) || string.IsNullOrWhiteSpace(entry.Password))
            {
                continue;
            }

            if (Accounts.GetAccount(entry.Username) != null)
            {
                skipped++;
                continue;
            }

            new Account(entry.Username, entry.Password);
            added++;
        }

        logger.Information(
            "InviteSync: added {Added}, skipped {Skipped} (already present)",
            added,
            skipped
        );
    }
}

public record InviteRoster
{
    [JsonPropertyName("invites")]
    public List<InviteEntry> Invites { get; set; } = new();
}

public record InviteEntry
{
    [JsonPropertyName("username")]
    public string Username { get; set; }

    [JsonPropertyName("password")]
    public string Password { get; set; }
}
