using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace InstantFriends;

/// <summary>One row of the friend list, copied out of InfoProxyFriendList when a refresh completes.</summary>
public sealed record FriendEntry(
    ulong ContentId,
    string Name,
    string FcTag,
    ushort HomeWorld,
    ushort CurrentWorld,
    ushort Location,
    byte Job,
    ulong Status,
    InfoProxyCommonList.DisplayGroup Group,
    bool IsOtherServer,
    bool PendingRequest,
    ushort FriendNumber, // CharacterData +0x24: the game's "Friend Number" order and its sort tie-break
    uint FriendSince,    // the value the game sorts "Oldest" / "Newest" by (proxy +0x37B0, per friend number)
    byte GrandCompany,
    byte ClientLanguage, // 0 JP, 1 EN, 2 DE, 3 FR, 0xFF none
    byte Languages,      // mask: 1 JP, 2 EN, 4 DE, 8 FR
    bool Checked = false) { // other world: the status comes from a single-friend reply, not the stale page


    public const ulong OnlineBit = 1ul << 47;

    public bool IsOnline => (Status & OnlineBit) != 0;
}
