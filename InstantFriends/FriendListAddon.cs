using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI;
using KamiToolKit.UI.ContextMenu;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using Lumina.Text.ReadOnly;

namespace InstantFriends;

/// <summary>Native (ATK) friend list window built with KamiToolKit, laid out like the game's Social > Friend List.</summary>
public sealed unsafe class FriendListAddon(FriendFetcher fetcher, Configuration config) : NativeAddon {
    private const float ControlHeight = 28.0f;
    private const float HeaderHeight = 22.0f;
    private const float FooterHeight = 20.0f;
    private const float Gap = 6.0f;
    private const float CircleSize = 28.0f;
    private const float TabHeight = 28.0f;

    // Loading bar at the right end of the footer.
    private const float LoadingWidth = 230.0f;
    private const float LoadingTextWidth = 96.0f;
    private const float BarHeight = 8.0f;
    private const float LoadingStay = 0.8f, LoadingFade = 0.6f; // seconds, after a load finishes
    private static readonly Vector4 ListBarColor = new(0.95f, 0.8f, 0.45f, 1.0f);
    private static readonly Vector4 StatusBarColor = new(0.5f, 0.75f, 1.0f, 1.0f);

    private SearchInputNode? searchNode;
    private CircleButtonNode? filterButton;
    private CircleButtonNode? sortButton;
    private CircleButtonNode? settingsButton;

    /// <summary>False on an untested game version: the menu relies on an event layout read from the exe.</summary>
    public bool GameMenuAllowed { get; init; } = true;

    /// <summary>Shown in the footer, e.g. that the plugin is in safe mode after a game update.</summary>
    public string? Notice { get; init; }

    /// <summary>Called after a setting in the gear menu changes.</summary>
    public Action? SettingsChanged { get; init; }

    /// <summary>
    /// Party Members and Player Search, shown in this window's tabs. Null leaves the tab bar out, as on an
    /// untested game version.
    /// </summary>
    public SocialLists? Lists { get; init; }

    /// <summary>Opens the Search Conditions window (Player Search tab).</summary>
    public Action? OpenSearchConditions { get; init; }

    // The tab on show; kept between opens, as the game's Social window keeps its tab.
    private SocialList activeTab = SocialList.Friends;
    private bool settingTab;
    private bool footerSearching;
    private float controlsRight, controlsY;
    private TabBarNode? tabBar;
    private CheckboxNode? onlineFirstBox;
    private CheckboxNode? onlineOnlyBox;
    private CircleButtonNode? statusesButton;
    private CircleButtonNode? refreshButton;
    private TextButtonNode? conditionsButton;

    /// <summary>Opens the settings window (Safe Mode or Fast Mode).</summary>
    public Action? OpenSettings { get; init; }
    private TextNode? statusNode;
    private ProgressBarNode? loadingBar;
    private TextNode? loadingText;
    private bool loadingShown;
    private readonly Stopwatch sinceLoadingEnded = new();
    private ListNode<FriendEntry, FriendListItemNode>? listNode;
    private ContextMenu? menu;

    private string search = string.Empty;

    protected override void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValueSpan) {
        var origin = ContentStartPosition;
        var size = ContentSize;
        menu = new ContextMenu();

        // Tabs like the game's Social window, all three shown here: the rows of every list look the same.
        if (Lists is not null) {
            tabBar = new TabBarNode {
                Position = origin,
                Size = new Vector2(size.X, TabHeight),
            };
            tabBar.AttachNode(this);
            tabBar.AddTab(TabLabel(SocialList.Party), () => SetTab(SocialList.Party));
            tabBar.AddTab(TabLabel(SocialList.Friends), () => SetTab(SocialList.Friends));
            tabBar.AddTab(TabLabel(SocialList.Search), () => SetTab(SocialList.Search));

            origin.Y += TabHeight + Gap;
            size.Y -= TabHeight + Gap;
        }

        // Control row: [search] [x Move online players to top] [x Online only] ...... (refresh) (filter) (sort)
        searchNode = new SearchInputNode {
            Position = origin,
            Size = new Vector2(Columns.NameX + Columns.NameWidth - 4.0f, ControlHeight),
            OnInputReceived = OnSearchChanged,
        };
        searchNode.AttachNode(this);

        var x = searchNode.Bounds.Right + Gap + 4.0f;
        var onlineFirst = onlineFirstBox = new CheckboxNode {
            Position = new Vector2(x, origin.Y + 2.0f),
            Size = new Vector2(240.0f, 24.0f),
            String = "Move online players to top of list.",
            IsChecked = config.OnlineFirst,
            OnChecked = value => { config.OnlineFirst = value; config.Save(); Rebuild(); },
        };
        onlineFirst.AttachNode(this);

        var onlineOnly = onlineOnlyBox = new CheckboxNode {
            Position = new Vector2(onlineFirst.Bounds.Right + Gap, origin.Y + 2.0f),
            Size = new Vector2(110.0f, 24.0f),
            String = "Online only",
            IsChecked = config.OnlineOnly,
            OnChecked = value => { config.OnlineOnly = value; config.Save(); Rebuild(); },
        };
        onlineOnly.AttachNode(this);

        // Player Search: where the checkboxes are on the other tabs.
        conditionsButton = new TextButtonNode {
            Position = origin, // the search box's place: that tab has no search box
            Size = new Vector2(160.0f, ControlHeight),
            String = "Search Conditions",
            IsVisible = false,
            OnClick = () => OpenSearchConditions?.Invoke(),
        };
        conditionsButton.AttachNode(this);

        var right = controlsRight = origin.X + size.X;
        controlsY = origin.Y;
        sortButton = Circle(CircleButtonIcon.Sort, right - CircleSize, origin.Y, OpenSortMenu);
        filterButton = Circle(CircleButtonIcon.Filter, right - 2 * CircleSize - 2.0f, origin.Y, OpenFilterMenu);
        // Two refreshes: the list itself and the status of friends on other worlds. The pulse icon is the game's
        // per-row status button. How each one asks the server depends on Safe Mode (see FriendFetcher.SafeMode).
        statusesButton = Circle(CircleButtonIcon.WavePulse, right - 3 * CircleSize - 4.0f, origin.Y, OnRefreshStatusesClicked);
        statusesButton.TextTooltip = "Refresh all Statuses";
        refreshButton = Circle(CircleButtonIcon.Refresh, right - 4 * CircleSize - 6.0f, origin.Y, OnRefreshClicked);
        refreshButton.TextTooltip = "Refresh Friends List";
        settingsButton = Circle(CircleButtonIcon.GearCog, right - 5 * CircleSize - 8.0f, origin.Y, OpenSettingsMenu);
        settingsButton.TextTooltip = "Settings";

        // Column headings with separators, like the game's table.
        var headerY = origin.Y + ControlHeight + Gap;
        // The name column starts at the status buttons, so its heading sits at the far left like the others.
        Heading(FriendView.TextName, origin.X + Columns.StatusButtonX - 4.0f, headerY, Columns.NameX + Columns.NameWidth);
        Heading(FriendView.TextClassJob, origin.X + Columns.JobX, headerY, Columns.JobWidth, separator: true);
        Heading(FriendView.TextLocation, origin.X + Columns.LocationX, headerY, Columns.LocationWidth, separator: true);
        Heading(FriendView.TextHomeWorld, origin.X + Columns.HomeX, headerY, Columns.HomeWidth, separator: true);
        Heading(FriendView.TextCompany, origin.X + Columns.CompanyX, headerY, Columns.CompanyWidth, separator: true);
        Heading(FriendView.TextLang, origin.X + Columns.LangX, headerY, Columns.LangWidth, separator: true);

        var rule = new HorizontalLineNode {
            Position = new Vector2(origin.X, headerY + HeaderHeight),
            Size = new Vector2(size.X, 4.0f),
        };
        rule.AttachNode(this);

        // Friend list fills the space between the headings and the footer.
        var listTop = headerY + HeaderHeight + 6.0f;
        listNode = new ListNode<FriendEntry, FriendListItemNode> {
            Position = new Vector2(origin.X, listTop),
            Size = new Vector2(size.X, origin.Y + size.Y - FooterHeight - Gap - listTop),
            ItemSpacing = 0.0f,
            EnableSelection = false,
            AutoResetScroll = false,
            PlaceholderString = "No friends to show.",
        };
        listNode.AttachNode(this);

        // Footer: what is shown, and how the last refresh went.
        statusNode = new TextNode {
            Position = new Vector2(origin.X, origin.Y + size.Y - FooterHeight),
            Size = new Vector2(size.X - LoadingWidth - Gap, FooterHeight),
            FontSize = 12,
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            AlignmentType = AlignmentType.Left,
            TextColor = ColorHelper.GetColor(3),
        };
        statusNode.AttachNode(this);

        // Loading bar: "Loading 60/200" and a slim bar, tucked into the footer's right end.
        var footerY = origin.Y + size.Y - FooterHeight;
        loadingText = new TextNode {
            Position = new Vector2(right - LoadingWidth, footerY),
            Size = new Vector2(LoadingTextWidth, FooterHeight),
            FontSize = 11,
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            AlignmentType = AlignmentType.Right,
            TextColor = ColorHelper.GetColor(3),
            IsVisible = false,
        };
        loadingText.AttachNode(this);
        loadingBar = new ProgressBarNode {
            Position = new Vector2(right - LoadingWidth + LoadingTextWidth + Gap, footerY + (FooterHeight - BarHeight) / 2.0f),
            Size = new Vector2(LoadingWidth - LoadingTextWidth - Gap, BarHeight),
            Progress = 0.0f,
            BarColor = ListBarColor,
            IsVisible = false,
        };
        loadingBar.AttachNode(this);
        loadingShown = false;

        fetcher.Refreshed += OnRefreshed;
        FriendListItemNode.RightClicked = OnRowRightClicked;
        FriendListItemNode.StatusClicked = OnRowStatusClicked;
        FriendListItemNode.IsStatusPending = fetcher.IsStatusPending;
        if (Lists is not null) Lists.Changed += OnListChanged;
        SetTab(Lists is null ? SocialList.Friends : activeTab); // loads that tab's list, as the game does on open
        UpdateStatus();
    }

    protected override void OnFinalize(AtkUnitBase* addon) {
        fetcher.Refreshed -= OnRefreshed;
        if (Lists is not null) Lists.Changed -= OnListChanged;
        tabBar = null;
        onlineFirstBox = null;
        onlineOnlyBox = null;
        statusesButton = null;
        refreshButton = null;
        conditionsButton = null;
        FriendListItemNode.RightClicked = null;
        FriendListItemNode.StatusClicked = null;
        FriendListItemNode.IsStatusPending = null;
        menu?.Dispose();
        menu = null;
        searchNode = null;
        filterButton = null;
        sortButton = null;
        settingsButton = null;
        statusNode = null;
        listNode = null;
        loadingBar = null;
        loadingText = null;
        base.OnFinalize(addon);
    }

    protected override void OnUpdate(AtkUnitBase* addon) {
        UpdateLoading();
        // "Searching…" ends by time when a search finds no one, without any list change to redraw on.
        if (Lists is not null && activeTab == SocialList.Search && Lists.Searching != footerSearching) {
            footerSearching = Lists.Searching;
            UpdateStatus();
        }
        base.OnUpdate(addon);
    }

    // The list load first, then the status check; after either ends the bar stays full a moment and fades.
    private void UpdateLoading() {
        if (loadingBar is null || loadingText is null || activeTab != SocialList.Friends) return;

        (int Done, int Total, string Label, Vector4 Color)? now = null;
        if (fetcher.LoadProgress is { } load) {
            now = (load.Loaded, load.Total, "Loading", ListBarColor);
        }
        else if (fetcher.CrossWorldPending > 0 && fetcher.CrossWorldRequested > 0) {
            var answered = Math.Min(fetcher.CrossWorldReplies, fetcher.CrossWorldRequested);
            now = (answered, fetcher.CrossWorldRequested, "Statuses", StatusBarColor);
        }

        if (now is { } n) {
            loadingShown = true;
            sinceLoadingEnded.Reset();
            loadingText.String = $"{n.Label} {n.Done}/{n.Total}";
            loadingBar.BarColor = n.Color;
            loadingBar.Progress = n.Total > 0 ? Math.Clamp((float)n.Done / n.Total, 0.0f, 1.0f) : 0.0f;
            SetLoadingAlpha(1.0f);
            return;
        }

        if (!loadingShown) return;
        if (!sinceLoadingEnded.IsRunning) {
            sinceLoadingEnded.Restart();
            loadingText.String = $"Updated {fetcher.Snapshot.Count}";
            loadingBar.Progress = 1.0f;
        }

        var t = (float)sinceLoadingEnded.Elapsed.TotalSeconds;
        var alpha = Math.Clamp(1.0f - (t - LoadingStay) / LoadingFade, 0.0f, 1.0f);
        SetLoadingAlpha(alpha);
        if (alpha <= 0.0f) {
            loadingShown = false;
            sinceLoadingEnded.Reset();
        }
    }

    private void SetLoadingAlpha(float alpha) {
        if (loadingBar is null || loadingText is null) return;
        var visible = alpha > 0.0f;
        loadingBar.IsVisible = visible;
        loadingText.IsVisible = visible;
        loadingBar.Alpha = alpha;
        loadingText.Alpha = alpha;
    }

    private CircleButtonNode Circle(CircleButtonIcon icon, float x, float y, Action onClick) {
        var button = new CircleButtonNode {
            Icon = icon,
            Position = new Vector2(x, y),
            Size = new Vector2(CircleSize, CircleSize),
            OnClick = onClick,
        };
        button.AttachNode(this);
        return button;
    }

    private void Heading(uint addonRow, float x, float y, float width, bool separator = false) {
        if (separator) {
            // VerticalLineNode is a horizontal line turned 90 degrees, so it draws to the left of Position.
            var line = new VerticalLineNode {
                Position = new Vector2(x - 2.0f, y),
                Width = 4.0f,
                Height = HeaderHeight,
            };
            line.AttachNode(this);
        }

        var text = new TextNode {
            Position = new Vector2(x + 4.0f, y),
            Size = new Vector2(width - 4.0f, HeaderHeight),
            String = FriendView.AddonText(addonRow),
            FontSize = 12,
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            AlignmentType = AlignmentType.Left,
            TextColor = ColorHelper.GetColor(2),
        };
        text.AttachNode(this);
    }

    private void OpenFilterMenu() {
        if (menu is null || filterButton is null) return;
        menu.Clear();
        foreach (sbyte group in new sbyte[] { -1, 0, 1, 2, 3, 4, 5, 6, 7 }) {
            var chosen = group;
            menu.AddItem(new ContextMenuItem {
                Name = FriendView.GroupName(group),
                IsEnabled = config.GroupFilter != group, // the current choice shows greyed out
                OnClick = () => { config.GroupFilter = chosen; config.Save(); Rebuild(resetScroll: true); },
            });
        }
        menu.Open(filterButton);
    }

    private void OpenSortMenu() {
        if (menu is null || sortButton is null) return;
        menu.Clear();
        foreach (var sort in Enum.GetValues<FriendSort>()) {
            var chosen = sort;
            menu.AddItem(new ContextMenuItem {
                Name = FriendView.SortName(sort),
                IsEnabled = config.Sort != sort,
                OnClick = () => { config.Sort = chosen; config.Save(); Rebuild(resetScroll: true); },
            });
        }
        menu.Open(sortButton);
    }

    private void OpenSettingsMenu() {
        if (menu is null || settingsButton is null) return;
        menu.Clear();
        menu.AddItem(new ContextMenuItem {
            Name = $"Current Mode: {(config.SafeMode ? "Safe Mode" : "Fast Mode")}",
            OnClick = () => OpenSettings?.Invoke(),
        });
        // KamiToolKit menus have no check marks, so the state is part of the name.
        menu.AddItem(new ContextMenuItem {
            Name = $"Open instead of the game's Friend List: {(config.ReplaceGameFriendList ? "On" : "Off")}",
            OnClick = () => {
                config.ReplaceGameFriendList = !config.ReplaceGameFriendList;
                config.Save();
                SettingsChanged?.Invoke();
            },
        });
        menu.Open(settingsButton);
    }

    private static string TabLabel(SocialList tab) => FriendView.AddonText(tab switch {
        SocialList.Party => FriendView.TextPartyMembers,
        SocialList.Search => FriendView.TextPlayerSearch,
        _ => FriendView.TextFriendList,
    });

    /// <summary>Shows a tab and loads its list the way the game's tab does when it opens.</summary>
    private void SetTab(SocialList tab) {
        if (settingTab) return; // SelectTab may call the tab's own click back
        activeTab = tab;
        settingTab = true;
        try { tabBar?.SelectTab(TabLabel(tab)); }
        finally { settingTab = false; }

        var friends = tab == SocialList.Friends;
        if (searchNode is not null) searchNode.IsVisible = friends;
        if (onlineFirstBox is not null) onlineFirstBox.IsVisible = friends;
        if (onlineOnlyBox is not null) onlineOnlyBox.IsVisible = friends;
        if (filterButton is not null) filterButton.IsVisible = friends;
        if (sortButton is not null) sortButton.IsVisible = friends;
        if (statusesButton is not null) statusesButton.IsVisible = friends;
        if (refreshButton is not null) {
            refreshButton.IsVisible = tab != SocialList.Search;
            refreshButton.HideTooltip();
            refreshButton.TextTooltip = friends ? "Refresh Friends List" : "Refresh Party Members";
        }
        if (conditionsButton is not null) {
            conditionsButton.IsVisible = tab == SocialList.Search;
        }
        if (listNode is not null) {
            listNode.PlaceholderString = tab switch {
                SocialList.Party => "You are not in a party.",
                SocialList.Search => "Up to 200 search results displayed.",
                _ => "No friends to show.",
            };
        }
        if (!friends) SetLoadingAlpha(0.0f);
        PackCircleButtons();

        if (friends) fetcher.Refresh();
        else if (tab == SocialList.Party) Lists?.RequestParty();
        Rebuild(resetScroll: true);
    }

    // The round buttons the tab shows, packed against the right edge with no gaps, in the friend list's order.
    private void PackCircleButtons() {
        var x = controlsRight;
        foreach (var button in new[] { sortButton, filterButton, statusesButton, refreshButton, settingsButton }) {
            if (button is null || !button.IsVisible) continue;
            x -= CircleSize;
            button.Position = new Vector2(x, controlsY);
            x -= 2.0f;
        }
    }

    private void OnListChanged(SocialList list) {
        if (list == activeTab) Rebuild();
    }

    /// <summary>Shows the Player Search tab, e.g. after a search from the Search Conditions window.</summary>
    public void ShowSearchResults() {
        if (!IsOpen) {
            activeTab = SocialList.Search;
            Open();
            return;
        }
        SetTab(SocialList.Search);
    }

    private void OnRowRightClicked(FriendEntry friend) {
        if (InternalAddon == null || !GameMenuAllowed) return;
        if (friend.Source != SocialList.Friends) {
            if (Lists?.OpenGameMenu(friend, InternalAddon->Id) != true) {
                Services.Log.Warning($"Could not open the game's menu for {friend.Name}; they are no longer in the game's list.");
            }
            return;
        }
        if (!fetcher.OpenGameMenu(friend.ContentId, InternalAddon->Id)) {
            Services.Log.Warning($"Could not open the friend menu for {friend.Name}; they are no longer in the game's list.");
        }
    }

    private void OnRefreshed(IReadOnlyList<FriendEntry> friends, RefreshStats stats) => Rebuild();

    private void OnRefreshClicked() {
        if (activeTab == SocialList.Party) {
            Lists?.RequestParty();
            return;
        }
        fetcher.Refresh();
        UpdateStatus();
    }

    private void OnRefreshStatusesClicked() {
        fetcher.RefreshStatuses();
        Rebuild();
    }

    private void OnRowStatusClicked(FriendEntry friend) {
        fetcher.CheckNow(friend.ContentId);
        Rebuild();
    }

    private void OnSearchChanged(ReadOnlySeString text) {
        search = text.ExtractText().Trim();
        Rebuild(resetScroll: true);
    }

    private void Rebuild(bool resetScroll = false) {
        if (listNode is null) return;
        listNode.Options = activeTab switch {
            SocialList.Party when Lists is not null => FriendView.Filter(Lists.Party, ""),
            SocialList.Search when Lists is not null => FriendView.Filter(Lists.Search, ""),
            _ => FriendView.Apply(fetcher.Snapshot, config, search),
        };
        if (resetScroll) listNode.ResetScroll();
        listNode.Update(); // lets each row refresh its status button

        if (filterButton is not null) filterButton.TextTooltip = $"{FriendView.AddonText(FriendView.TextFilterGroups)}: {FriendView.GroupName(config.GroupFilter)}";
        if (sortButton is not null) sortButton.TextTooltip = $"{FriendView.AddonText(FriendView.TextSort)}: {FriendView.SortName(config.Sort)}";
        UpdateStatus();
    }

    /// <summary>Redraws the footer, e.g. after the loading mode changes.</summary>
    public void RefreshFooter() => UpdateStatus();

    private void UpdateStatus() {
        if (statusNode is null) return;

        if (activeTab != SocialList.Friends && Lists is not null) {
            var rows = activeTab == SocialList.Party ? Lists.Party : Lists.Search;
            var shownRows = listNode?.Options.Count ?? rows.Count;
            statusNode.String = activeTab == SocialList.Party
                ? $"{shownRows}/{rows.Count} party members · {rows.Count(f => f.IsOnline)} online"
                : Lists.Searching ? "Searching…" : $"{shownRows}/{rows.Count} search results (up to 200)";
            return;
        }

        var friends = fetcher.Snapshot;
        var online = friends.Count(f => f.IsOnline);
        var shown = listNode?.Options.Count ?? friends.Count;
        var requests = friends.Count(f => f.IncomingRequest);
        var summary = (Notice is null ? "" : Notice + " · ")
                      + (config.SafeMode ? "Safe Mode · " : "Fast Mode · ")
                      + (requests > 0 ? $"{requests} friend request{(requests == 1 ? "" : "s")} · " : "")
                      + $"{shown}/{friends.Count} shown · {online} online · {FriendView.GroupName(config.GroupFilter)} · {FriendView.SortName(config.Sort)}";

        if (fetcher.IsRefreshing) {
            statusNode.String = $"{summary} · refreshing…";
        }
        else if (fetcher.LastStats is { } stats) {
            var mode = stats.Fallback ? "fallback" : stats.Parallel ? "parallel" : "one by one";
            var crossWorld = fetcher.CrossWorldRequested > 0
                ? $" · other worlds {Math.Min(fetcher.CrossWorldReplies, fetcher.CrossWorldRequested)}/{fetcher.CrossWorldRequested}" + (fetcher.CrossWorldPending > 0
                    ? fetcher.GameStatusCheckActive ? $" ({fetcher.CrossWorldPending} left, the game's check)" : $" ({fetcher.CrossWorldPending} left, ~{FormatEta(fetcher.CrossWorldRemaining)})"
                    : "")
                : string.Empty;
            statusNode.String = $"{summary} · {stats.Pages} pages in {stats.ElapsedMs} ms ({mode}){crossWorld}";
        }
        else {
            statusNode.String = summary;
        }
    }

    private static string FormatEta(TimeSpan t) =>
        t.TotalSeconds < 60 ? $"{Math.Max(1, (int)t.TotalSeconds)} s" : $"{(int)t.TotalMinutes} min {t.Seconds:00} s";
}
