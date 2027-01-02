using FFXIVClientStructs.FFXIV.Client.UI.Info;

namespace InstantFriends;

/// <summary>One row of the friend list, copied out of InfoProxyFriendList when a refresh completes.</summary>
/// <summary>The Social window list an entry was read from.</summary>
public enum SocialList : byte {
    Friends,
    Party,
    Search,
}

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
    byte Relation,       // ExtraFlags & 0xF0: 0x10 friend, 0x20 request you sent, 0x30 request to you
    ushort FriendNumber, // CharacterData +0x24: the game's "Friend Number" order and its sort tie-break
    uint FriendSince,    // the value the game sorts "Oldest" / "Newest" by (proxy +0x37B0, per friend number)
    byte GrandCompany,
    byte ClientLanguage, // 0 JP, 1 EN, 2 DE, 3 FR, 0xFF none
    byte Languages,      // mask: 1 JP, 2 EN, 4 DE, 8 FR
    byte TravelFlags,    // CharacterData +0x30 (ClientStructs calls it Sex): 4 on another world, 8 travelling from another data center
    bool Checked = false) { // other world: the status comes from a single-friend reply, not the stale page


    public const ulong OnlineBit = 1ul << 47;

    // InfoProxyFriendList::EndRequest (0x14096AFC0) counts 0x10 entries as friends and 0x30 entries as
    // requests waiting for you (their count drives the "friend request" notice); AgentFriendlist's menu
    // (0x14051C3C0) opens a different context menu for each kind.
    public const byte RelationFriend = 0x10, RelationSent = 0x20, RelationIncoming = 0x30;

    /// <summary>Friends, party members or player search results; the rows look the same for all three.</summary>
    public SocialList Source { get; init; } = SocialList.Friends;

    public bool PendingRequest => Relation != RelationFriend;
    public bool IncomingRequest => Relation == RelationIncoming;

    /// <summary>
    /// On another world as the game decides it (InfoProxyCommonList slot 21, 0x14095CC70, which picks the
    /// friends its "retrieve online status" checks): the other-server flag, or travel flag 4, which a friend
    /// from your world gets while visiting another one; or a traveller (flag 8) whose home world is unknown.
    /// The page sends no zone or live status for them, so the row shows "Online Status Unknown" until checked.
    /// </summary>
    public bool OnOtherWorld => IsOtherServer || (TravelFlags & 4) != 0 || ((TravelFlags & 8) != 0 && HomeWorld is 0 or 0xFFFF);

    public bool IsOnline => (Status & OnlineBit) != 0;
}
