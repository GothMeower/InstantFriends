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

    public static List<FriendEntry> Apply(IEnumerable<FriendEntry> friends, Configuration config, string search) {
        var rows = friends
            .Where(f => !config.OnlineOnly || f.IsOnline)
            .Where(f => config.GroupFilter < 0 || (sbyte)f.Group == config.GroupFilter)
            .Where(f => search.Length == 0 || f.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();

        rows.Sort((a, b) => {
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
    public static uint StatusIcon(ulong mask) {
        var sheet = Services.Data.GetExcelSheet<OnlineStatus>();
        uint icon = 0;
        var best = -1;
        for (var bit = 0; bit < 64; bit++) {
            if ((mask & (1ul << bit)) == 0) continue;
            if (sheet.GetRowOrDefault((uint)bit) is not { } row || row.Icon == 0) continue;
            if (row.Priority <= best) continue;
            best = row.Priority;
            icon = row.Icon;
        }
        return icon;
    }
}

/// <summary>Column positions inside a row; the header uses the same numbers so they line up.</summary>
internal static class Columns {
    public const float StatusButtonX = 2, StatusButtonSize = 22; // other worlds only, like the game
    public const float StatusX = 26, StatusSize = 22;
    public const float NameX = 52, NameWidth = 170;
    public const float JobX = 226, JobWidth = 62;
    public const float LocationX = 292, LocationWidth = 180;
    public const float HomeX = 476, HomeWidth = 110;
    public const float CompanyX = 590, CompanyWidth = 84;
    public const float LangX = 678, LangWidth = 64;
    public const float RowWidth = LangX + LangWidth;
}
