using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;

namespace InstantFriends;

/// <summary>Game text, names and the sort / filter rules shared by the window and its rows.</summary>
internal static unsafe class FriendView {
    // Addon sheet rows the game's own friend list uses.
    public const uint TextNone = 1669, TextAllFriends = 1670, TextFilterGroups = 1671, TextSort = 1677;
    public const uint TextRetrieveStatus = 10950; // the game's tooltip on its per-row status button
    public const uint TextStatusUnknown = 10956;  // "Online Status Unknown", the game's tooltip before a check
    // The Social window's three tabs.
    public const uint TextPartyMembers = 960, TextFriendList = 961, TextPlayerSearch = 963;
    public const uint TextName = 2574, TextClassJob = 2575, TextLocation = 2577, TextLang = 2579, TextCompany = 2585, TextHomeWorld = 10954;

    private static readonly uint[] SortText = [1676, 1673, 1674, 1675, 10954];

    // UiDataModule keeps the seven group names as Utf8Strings from +0x208 (AgentFriendlist 0x14051F2A0).
    private const int GroupNamesOffset = 0x208;
    private const int Utf8StringSize = 0x68;

    public static string AddonText(uint row)
        => Services.Data.GetExcelSheet<Addon>().GetRowOrDefault(row)?.Text.ExtractText() ?? string.Empty;

    public static string SortName(FriendSort sort) => AddonText(SortText[(int)sort]);

    public static string GroupName(sbyte group) {
        switch (group) {
            case < 0: return AddonText(TextAllFriends);
            case 0: return AddonText(TextNone);
        }

        var uiData = UiDataModule.Instance();
        if (uiData != null) {
            var name = (Utf8String*)((byte*)uiData + GroupNamesOffset + (group - 1) * Utf8StringSize);
            var text = name->ToString();
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }

        return $"Group {group}";
    }

    /// <summary>Party members and search results: the game's own order, narrowed by the search box.</summary>
    public static List<FriendEntry> Filter(IEnumerable<FriendEntry> entries, string search) {
        return entries.Where(f => search.Length == 0 || f.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static List<FriendEntry> Apply(IEnumerable<FriendEntry> friends, Configuration config, string search) {

        // Requests are never online and have no group, so the filters would hide them; only search applies.
        var rows = friends
            .Where(f => f.PendingRequest || !config.OnlineOnly || f.IsOnline)
            .Where(f => f.PendingRequest || config.GroupFilter < 0 || (sbyte)f.Group == config.GroupFilter)
            .Where(f => search.Length == 0 || f.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();

        rows.Sort((a, b) => {
            // Requests to you first, then the ones you sent, then friends.
            var rank = RequestRank(a).CompareTo(RequestRank(b));
            if (rank != 0) return rank;
            if (config.OnlineFirst && a.IsOnline != b.IsOnline) return a.IsOnline ? -1 : 1;

            var order = config.Sort switch {
                FriendSort.Oldest => a.FriendSince.CompareTo(b.FriendSince),
                FriendSort.Newest => b.FriendSince.CompareTo(a.FriendSince),
                FriendSort.Alphabetical => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
                FriendSort.HomeWorld => string.Compare(WorldName(a.HomeWorld), WorldName(b.HomeWorld), StringComparison.OrdinalIgnoreCase) is var w and not 0
                    ? w
                    : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
                _ => 0,
            };

            // The game breaks every tie by friend number.
            return order != 0 ? order : a.FriendNumber.CompareTo(b.FriendNumber);
        });

        return rows;
    }

    private static int RequestRank(FriendEntry f) => f.IncomingRequest ? 0 : f.PendingRequest ? 1 : 2;

    private static readonly Dictionary<ushort, string> Worlds = [];
    private static readonly Dictionary<ushort, string> Zones = [];

    public static string WorldName(ushort id) {
        if (id == 0) return string.Empty;
        if (Worlds.TryGetValue(id, out var name)) return name;
        name = Services.Data.GetExcelSheet<World>().GetRowOrDefault(id)?.Name.ExtractText() ?? string.Empty;
        Worlds[id] = name;
        return name;
    }

    public static string ZoneName(ushort territoryId) {
        if (territoryId == 0) return string.Empty;
        if (Zones.TryGetValue(territoryId, out var name)) return name;
        name = Services.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territoryId)?.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty;
        Zones[territoryId] = name;
        return name;
    }

    /// <summary>Status is a bit mask whose bit numbers are OnlineStatus row ids; the highest priority one wins.</summary>
    public const uint StatusOffline = 10, StatusNewAdventurer = 32;
    public const uint StatusAwaitingApproval = 6; // "Waiting for Friend List Approval", the game's icon for both kinds of request

    /// <summary>
    /// The OnlineStatus row the game shows for a status mask, picked the way 0x140107AF0 does: of bits 0-47
    /// whose row is marked for lists, the lowest Priority wins (0 counts as the least important); none is Offline.
    /// Busy is 7, AFK 13, Party Leader 26, New Adventurer 36, Online 37.
    /// </summary>
    public static uint StatusId(ulong mask, ulong exclude = 0) {
        var sheet = Services.Data.GetExcelSheet<OnlineStatus>();
        mask &= ~exclude;
        var best = StatusOffline;
        var bestRank = int.MaxValue;
        for (var bit = 0u; bit < 48; bit++) {
            if ((mask & (1ul << (int)bit)) == 0) continue;
            if (sheet.GetRowOrDefault(bit) is not { List: true } row) continue;
            var rank = row.Priority == 0 ? 256 : row.Priority;
            if (rank >= bestRank) continue;
            bestRank = rank;
            best = bit;
        }
        return best;
    }

    public static uint StatusIconOf(uint statusId) =>
        Services.Data.GetExcelSheet<OnlineStatus>().GetRowOrDefault(statusId)?.Icon ?? 0;

    public static string StatusName(uint statusId) =>
        Services.Data.GetExcelSheet<OnlineStatus>().GetRowOrDefault(statusId)?.Name.ExtractText() ?? "";
}

/// <summary>Column positions inside a row; the header uses the same numbers so they line up.</summary>
internal static class Columns {
    public const float StatusButtonX = 2, StatusButtonSize = 22; // other worlds only, like the game
    public const float StatusX = 26, StatusSize = 22;
    public const float SproutSize = 18, SproutGap = 2; // before the name, like the party list
    public const float NameX = 52, NameWidth = 170;
    public const float JobX = 226, JobWidth = 62;
    public const float LocationX = 292, LocationWidth = 228;
    public const float HomeX = 524, HomeWidth = 110;
    public const float CompanyX = 638, CompanyWidth = 84;
    public const float LangX = 726, LangWidth = 36; // "EDF" and no more
    public const float RowWidth = LangX + LangWidth;
}
