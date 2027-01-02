using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace InstantFriends;

/// <summary>
/// The Social window's other two lists, Party Members and Player Search, read from the game's own lists.
/// </summary>
/// <remarks>
/// Both are InfoProxyCommonList like the friend list (InfoProxyPartyMember, InfoProxySearch), so their rows
/// are read the same way. Nothing here builds a packet: the party list is asked for with the game's own
/// RequestData (vtable slot 3, the 0x184 list request the Party Members tab sends when it opens), and the
/// right-click menus are the game's, opened through each tab's agent as the game's windows do.
/// </remarks>
public sealed unsafe class SocialLists : IDisposable {
    private const int RequestDataSlot = 3;
    private const int AgentProxyOffset = 0x30; // AgentPartyMember / AgentSearch: their list, set on first use
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);

    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private TimeSpan lastPoll;
    private ulong partySignature, searchSignature;

    // While a game menu is open, its agent is lent our window id (as FriendFetcher.OpenGameMenu does).
    private AgentInterface* menuAgent;
    private uint menuSavedAddonId;
    private int menuFrames;
    private bool menuSeenOpen;

    public IReadOnlyList<FriendEntry> Party { get; private set; } = [];
    public IReadOnlyList<FriendEntry> Search { get; private set; } = [];

    /// <summary>Raised on the game thread when the party members or search results change.</summary>
    public event Action<SocialList>? Changed;

    /// <summary>False on an untested game version: the menus rely on event layouts read from the exe.</summary>
    public bool GameMenuAllowed { get; init; } = true;

    public SocialLists() {
        Services.Framework.Update += OnFrameworkUpdate;
        Poll(force: true);
    }

    public void Dispose() {
        Services.Framework.Update -= OnFrameworkUpdate;
        RestoreMenuOwner();
    }

    /// <summary>Asks the server for the party list, as the game's Party Members tab does when it opens.</summary>
    public void RequestParty() {
        var proxy = InfoProxyPartyMember.Instance();
        if (proxy == null) return;
        var request = (delegate* unmanaged<InfoProxyPartyMember*, void>)(*(nint**)proxy)[RequestDataSlot];
        request(proxy);
    }

    // --- Player Search --------------------------------------------------------------------------------
    // InfoProxySearch holds the conditions the search request sends (0xC0 bytes from +0xD0); RequestData
    // (0x14096FBC0) sends them as opcode 0x19B. The setters the game's Search button calls are plain stores,
    // done here in the same order with the same values.
    private const int SearchLocationCount = 0xD0, SearchJobs = 0xD8, SearchLevelMin = 0xE0, SearchLevelMax = 0xE2,
                      SearchGrandCompany = 0xE8, SearchLanguages = 0xF0, SearchStatuses = 0xF8, SearchLocations = 0x100,
                      SearchName = 0x164, SearchUnk184 = 0x184;
    private const int MaxLocations = 50;
    // The game's Search button does nothing while this byte is set (FUN_1400E18C0 -> 0x142AFD928).
    private const long SearchBlockedRva = 0x142AFD928 - 0x140000000;

    /// <summary>True from a search until its results arrive (or a few seconds pass).</summary>
    public bool Searching => searchStartedAt is { } t && clock.Elapsed - t < TimeSpan.FromSeconds(8);
    private TimeSpan? searchStartedAt;

    /// <summary>
    /// Searches with the game's own request, filled in as the game's Search button fills it (0x140527740).
    /// Returns why not, or null when the request went out.
    /// </summary>
    public string? StartSearch(SearchConditions conditions) {
        var proxy = InfoProxySearch.Instance();
        if (proxy == null) return "The game's player search isn't available.";

        var module = System.Diagnostics.Process.GetCurrentProcess().MainModule!.BaseAddress;
        if (*(byte*)(module + (nint)SearchBlockedRva) != 0) return "The game isn't allowing a search right now.";

        var p = (byte*)proxy;

        // Reset (0x14096FED0).
        *(ulong*)(p + SearchLevelMin) = 0x630001;
        new Span<byte>(p + SearchName, 0x20).Clear();
        *(uint*)(p + SearchUnk184) = 0;
        *(ulong*)(p + SearchJobs) = ulong.MaxValue;
        *(ulong*)(p + SearchLanguages) = 0xFF;
        *(ulong*)(p + SearchGrandCompany) = 0xFF;
        *(ulong*)(p + SearchStatuses) = 0;
        p[SearchLocationCount] = 0;
        new Span<byte>(p + SearchLocations, MaxLocations * 2).Clear();

        // Name (0x14096FF60): 32 bytes, at most 15 characters.
        var name = conditions.Name.Trim();
        if (name.Length > SearchConditions.MaxNameLength) name = name[..SearchConditions.MaxNameLength];
        var bytes = Encoding.UTF8.GetBytes(name);
        bytes.AsSpan(0, Math.Min(bytes.Length, 0x1F)).CopyTo(new Span<byte>(p + SearchName, 0x1F));

        // Jobs (0x14096FF80): bit (ClassJob - 1) for each ticked job.
        ulong jobs = 0;
        foreach (var job in SearchData.JobOrder) {
            if (conditions.Jobs.Contains(job)) jobs |= 1ul << (job - 1);
        }
        *(ulong*)(p + SearchJobs) = jobs;

        // Levels (0x14096FF90).
        var min = Math.Clamp(conditions.LevelMin, 1, SearchConditions.LevelCap);
        var max = Math.Clamp(conditions.LevelMax, 1, SearchConditions.LevelCap);
        *(ushort*)(p + SearchLevelMin) = (ushort)Math.Min(min, max);
        *(ushort*)(p + SearchLevelMax) = (ushort)Math.Max(min, max);

        // Languages (0x14096FFB0): the ticked mask.
        *(ulong*)(p + SearchLanguages) = conditions.Languages;

        // Online statuses (0x14096FFF0): bit per OnlineStatus id; none means everyone online.
        ulong statuses = 0;
        foreach (var status in SearchData.StatusOrder) {
            if (conditions.Statuses.Contains(status)) statuses |= 1ul << status;
        }
        *(ulong*)(p + SearchStatuses) = statuses == 0 ? SearchData.AnyOnlineMask : statuses;

        // Grand Company (0x14096FFD0): the ticked companies as bits 1-3, or 0xFF for any.
        byte companies = 0;
        foreach (var gc in conditions.GrandCompanies) companies |= (byte)(1 << (gc - 1));
        *(ulong*)(p + SearchGrandCompany) = companies == 0 ? (byte)0xFF : (byte)(companies * 2);

        // Areas (0x140970000): each ticked one, or every area when none is ticked.
        var areas = conditions.Areas.Count > 0
            ? SearchData.AllAreaIds.Where(conditions.Areas.Contains).ToList()
            : SearchData.AllAreaIds.ToList();
        foreach (var area in areas.Take(MaxLocations)) {
            *(ushort*)(p + SearchLocations + p[SearchLocationCount] * 2) = area;
            p[SearchLocationCount]++;
        }

        var request = (delegate* unmanaged<InfoProxySearch*, void>)(*(nint**)proxy)[RequestDataSlot];
        request(proxy);
        searchStartedAt = clock.Elapsed;
        Services.Log.Info($"Player search sent: name \"{name}\", {conditions.Jobs.Count} jobs, levels {min}-{max}, {areas.Count} areas.");
        return null;
    }

    private void OnFrameworkUpdate(IFramework framework) {
        WatchMenu();
        if (clock.Elapsed - lastPoll >= PollEvery) Poll(force: false);
    }

    // The lists change when the server answers, whoever asked; re-read them when their contents change.
    private void Poll(bool force) {
        lastPoll = clock.Elapsed;

        var party = InfoProxyPartyMember.Instance();
        if (party != null) {
            var signature = Signature(&party->InfoProxyCommonList);
            if (force || signature != partySignature) {
                partySignature = signature;
                Party = FriendFetcher.ReadEntries(&party->InfoProxyCommonList, SocialList.Party);
                if (!force) Changed?.Invoke(SocialList.Party);
            }
        }

        var search = InfoProxySearch.Instance();
        if (search != null) {
            var signature = Signature(&search->InfoProxyCommonList);
            if (force || signature != searchSignature) {
                searchSignature = signature;
                Search = FriendFetcher.ReadEntries(&search->InfoProxyCommonList, SocialList.Search);
                if (!force && Search.Count > 0) searchStartedAt = null; // a new search may empty the list first
                if (!force) Changed?.Invoke(SocialList.Search);
            }
        }
    }

    private static ulong Signature(InfoProxyCommonList* common) {
        var count = common->InfoProxyPageInterface.InfoProxyInterface.EntryCount;
        var hash = 1469598103934665603ul ^ count;
        for (var i = 0; i < count; i++) {
            var c = common->CharData + i;
            hash = (hash ^ c->ContentId) * 1099511628211ul;
            hash = (hash ^ (ulong)c->State) * 1099511628211ul;
            hash = (hash ^ ((ulong)c->Location << 32 | (ulong)c->CurrentWorld << 16 | c->Job)) * 1099511628211ul;
        }
        return hash;
    }

    /// <summary>Opens the game's own right-click menu for a party member or search result.</summary>
    public bool OpenGameMenu(FriendEntry entry, uint ownerAddonId) {
        if (!GameMenuAllowed) return false;

        AgentInterface* agent;
        InfoProxyCommonList* common;
        if (entry.Source == SocialList.Party) {
            agent = AgentModule.Instance()->GetAgentByInternalId(AgentId.PartyMember);
            var proxy = InfoProxyPartyMember.Instance();
            common = proxy == null ? null : &proxy->InfoProxyCommonList;
        }
        else if (entry.Source == SocialList.Search) {
            agent = AgentModule.Instance()->GetAgentByInternalId(AgentId.Search);
            var proxy = InfoProxySearch.Instance();
            common = proxy == null ? null : &proxy->InfoProxyCommonList;
        }
        else {
            return false;
        }
        if (agent == null || common == null) return false;

        var index = -1;
        var count = (int)common->InfoProxyPageInterface.InfoProxyInterface.EntryCount;
        for (var i = 0; i < count; i++) {
            if (common->CharData[i].ContentId == entry.ContentId) {
                index = i;
                break;
            }
        }
        if (index < 0) return false;

        // The agents only learn their list when their own window first opens; the menu needs it.
        var agentProxy = (nint*)((byte*)agent + AgentProxyOffset);
        if (*agentProxy == 0) *agentProxy = (nint)common;

        if (menuAgent == null) {
            menuAgent = agent;
            menuSavedAddonId = agent->AddonId;
        }
        agent->AddonId = ownerAddonId;
        menuFrames = 0;
        menuSeenOpen = false;

        AtkValue result;
        if (entry.Source == SocialList.Party) {
            // AgentPartyMember ReceiveEvent 0x140521F20, event 0: (1, _, index) opens the member's menu.
            var values = stackalloc AtkValue[3];
            values[0].SetInt(1);
            values[1].SetInt(0);
            values[2].SetUInt((uint)index);
            agent->ReceiveEvent(&result, values, 3, 0);
        }
        else {
            // AgentSearch ReceiveEvent 0x140525CC0, event 0: (1, index) opens the result's menu.
            var values = stackalloc AtkValue[2];
            values[0].SetInt(1);
            values[1].SetInt(index);
            agent->ReceiveEvent(&result, values, 2, 0);
        }
        return true;
    }

    private void WatchMenu() {
        if (menuAgent == null) return;
        menuFrames++;

        var context = AgentContext.Instance();
        var open = context != null && context->AgentInterface.IsAgentActive();
        var yesNo = Services.GameGui.GetAddonByName("SelectYesno").Address != 0;
        if (open || yesNo) {
            menuSeenOpen = true;
            return;
        }

        // Give the menu a moment to appear before deciding it has closed.
        if (menuSeenOpen || menuFrames > 30) RestoreMenuOwner();
    }

    private void RestoreMenuOwner() {
        if (menuAgent == null) return;
        menuAgent->AddonId = menuSavedAddonId;
        menuAgent = null;
    }
}
