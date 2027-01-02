using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace InstantFriends;

/// <summary>
/// What the game's Search Conditions window lets you choose, in the same form as its agent (AgentSearch)
/// keeps it. <see cref="SocialLists.StartSearch"/> turns it into the search list's fields the way the
/// game's Search button does (0x140527740).
/// </summary>
public sealed class SearchConditions {
    public const int MaxNameLength = 15; // the game cuts the name at 15 characters
    public const int LevelCap = 100;

    public string Name { get; set; } = string.Empty;

    /// <summary>ClassJob ids. All ticked by default, as in the game.</summary>
    public HashSet<byte> Jobs { get; } = [.. SearchData.JobOrder];

    public int LevelMin { get; set; } = 1;
    public int LevelMax { get; set; } = LevelCap;

    /// <summary>1 Japanese, 2 English, 4 German, 8 French.</summary>
    public byte Languages { get; set; } = 0x0F;

    /// <summary>Grand Company ids 1-3. None ticked means any company, or none.</summary>
    public HashSet<byte> GrandCompanies { get; } = [];

    /// <summary>OnlineStatus ids from the game's list. None ticked means everyone online.</summary>
    public HashSet<byte> Statuses { get; } = [];

    /// <summary>PlayerSearchSubLocation location ids. None ticked means every area.</summary>
    public HashSet<ushort> Areas { get; } = [];

    public void Reset() {
        Name = string.Empty;
        Jobs.Clear();
        Jobs.UnionWith(SearchData.JobOrder);
        LevelMin = 1;
        LevelMax = LevelCap;
        Languages = 0x0F;
        GrandCompanies.Clear();
        Statuses.Clear();
        Areas.Clear();
    }
}

/// <summary>The game's tables behind the Search Conditions window.</summary>
public static class SearchData {
    /// <summary>The 43 job checkboxes in the game's order (0x14217D260): tanks, healers, melee, ranged, casters, DoH/DoL.</summary>
    public static readonly byte[] JobOrder = [
        19, 21, 32, 37, 1, 3,                  // PLD WAR DRK GNB GLA MRD
        24, 28, 33, 40, 6,                     // WHM SCH AST SGE CNJ
        20, 22, 30, 34, 39, 41, 43, 2, 4, 29,  // MNK DRG NIN SAM RPR VPR BST PGL LNC ROG
        23, 31, 38, 5,                         // BRD MCH DNC ARC
        25, 27, 35, 42, 36, 7, 26,             // BLM SMN RDM PCT BLU THM ACN
        8, 9, 10, 11, 12, 13, 14, 15,          // CRP BSM ARM GSM LTW WVR ALC CUL
        16, 17, 18,                            // MIN BTN FSH
    ];

    /// <summary>The 15 online status checkboxes in the game's order (0x14217D250), OnlineStatus ids.</summary>
    public static readonly byte[] StatusOrder = [26, 23, 36, 21, 17, 43, 15, 12, 32, 31, 27, 28, 29, 30, 22];

    /// <summary>Sent when no status is ticked: everyone online (OnlineStatus 47).</summary>
    public const ulong AnyOnlineMask = 1ul << 47;

    public const int JobIconBase = 62000; // the icon the game's job checkboxes use: 62000 + ClassJob id

    public sealed record Area(ushort Id, string Name, byte Order);

    public sealed record Region(byte Id, string Name, byte Order, IReadOnlyList<Area> Areas);

    private static IReadOnlyList<Region>? regions;

    /// <summary>
    /// The area checkboxes: PlayerSearchLocation (regions) and PlayerSearchSubLocation (areas, at most 5
    /// each), both in the game's display order.
    /// </summary>
    public static IReadOnlyList<Region> Regions => regions ??= LoadRegions();

    private static IReadOnlyList<Region> LoadRegions() {
        var locations = Services.Data.Excel.GetSheet<RawRow>(name: "PlayerSearchLocation");
        var subLocations = Services.Data.Excel.GetSheet<RawRow>(name: "PlayerSearchSubLocation");

        // PlayerSearchSubLocation: 0 order (u8), 1 location id (sent to the server), 2 region, 3 name.
        var areas = subLocations
            .Where(r => Convert.ToInt32(r.ReadColumn(2)) > 0)
            .Select(r => (Region: (byte)Convert.ToInt32(r.ReadColumn(2)),
                          Area: new Area((ushort)Convert.ToInt32(r.ReadColumn(1)), r.ReadStringColumn(3).ExtractText(), (byte)Convert.ToInt32(r.ReadColumn(0)))))
            .ToList();

        // PlayerSearchLocation: 0 order (u8), 1 name. Row 0 is "not set".
        return locations
            .Where(r => r.RowId > 0)
            .Select(r => new Region((byte)r.RowId, r.ReadStringColumn(1).ExtractText(), (byte)Convert.ToInt32(r.ReadColumn(0)),
                                    areas.Where(a => a.Region == r.RowId).Select(a => a.Area).OrderBy(a => a.Order).ToList()))
            .Where(r => r.Areas.Count > 0)
            .OrderBy(r => r.Order)
            .ToList();
    }

    public static IEnumerable<ushort> AllAreaIds => Regions.SelectMany(r => r.Areas).Select(a => a.Id);

    public static string JobAbbreviation(byte job) =>
        Services.Data.GetExcelSheet<ClassJob>().GetRowOrDefault(job)?.Abbreviation.ExtractText() ?? job.ToString();

    public static string GrandCompanyName(byte id) =>
        Services.Data.GetExcelSheet<GrandCompany>().GetRowOrDefault(id)?.Name.ExtractText() ?? id.ToString();
}
