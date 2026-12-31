using System;
using Dalamud.Configuration;

namespace InstantFriends;

/// <summary>Same five orders as the game's friend list sort menu (InfoProxyCommonList.Sorting).</summary>
public enum FriendSort : byte {
    FriendNumber,
    Oldest,
    Newest,
    Alphabetical,
    HomeWorld,
}

public sealed class Configuration : IPluginConfiguration {
    public int Version { get; set; } = 1;

    public FriendSort Sort { get; set; } = FriendSort.Alphabetical;

    /// <summary>-1 all friends, 0 no group, 1-7 the game's seven friend groups.</summary>
    public sbyte GroupFilter { get; set; } = -1;

    public bool OnlineFirst { get; set; } = true;

    public bool OnlineOnly { get; set; }

    /// <summary>Milliseconds between other-world status checks, from the last answered one.</summary>
    public int StatusPaceMs { get; set; } = 2800;

    /// <summary>Open Instant Friends whenever the game would open its own friend list.</summary>
    public bool ReplaceGameFriendList { get; set; }

    /// <summary>A game version the user chose to run the full feature set on (/ifl allowversion).</summary>
    public string? AllowedGameVersion { get; set; }

    /// <summary>Puts hand-edited or old values back in range.</summary>
    public void Clamp() {
        StatusPaceMs = Math.Clamp(StatusPaceMs, 500, 10000);
        if (GroupFilter is < -1 or > 7) GroupFilter = -1;
        if (!Enum.IsDefined(Sort)) Sort = FriendSort.Alphabetical;
    }

    public void Save() => Services.PluginInterface.SavePluginConfig(this);
}
