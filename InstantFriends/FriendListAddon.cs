using System;
using System.Collections.Generic;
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
    private TextNode? statusNode;
    private ListNode<FriendEntry, FriendListItemNode>? listNode;
    private ContextMenu? menu;

    private string search = string.Empty;

    protected override void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValueSpan) {
        var origin = ContentStartPosition;
        var size = ContentSize;
        menu = new ContextMenu();

        // Control row: [search] [x Move online players to top] [x Online only] ...... (refresh) (filter) (sort)
        searchNode = new SearchInputNode {
            Position = origin,
            Size = new Vector2(Columns.NameX + Columns.NameWidth - 4.0f, ControlHeight),
            OnInputReceived = OnSearchChanged,
        };
        searchNode.AttachNode(this);

        var x = searchNode.Bounds.Right + Gap + 4.0f;
        var onlineFirst = new CheckboxNode {
            Position = new Vector2(x, origin.Y + 2.0f),
            Size = new Vector2(240.0f, 24.0f),
            String = "Move online players to top of list.",
            IsChecked = config.OnlineFirst,
            OnChecked = value => { config.OnlineFirst = value; config.Save(); Rebuild(); },
        };
        onlineFirst.AttachNode(this);

        var onlineOnly = new CheckboxNode {
            Position = new Vector2(onlineFirst.Bounds.Right + Gap, origin.Y + 2.0f),
            Size = new Vector2(110.0f, 24.0f),
            String = "Online only",
            IsChecked = config.OnlineOnly,
            OnChecked = value => { config.OnlineOnly = value; config.Save(); Rebuild(); },
        };
        onlineOnly.AttachNode(this);

        var right = origin.X + size.X;
        sortButton = Circle(CircleButtonIcon.Sort, right - CircleSize, origin.Y, OpenSortMenu);
        filterButton = Circle(CircleButtonIcon.Filter, right - 2 * CircleSize - 2.0f, origin.Y, OpenFilterMenu);
        // Two refreshes: the list itself (fast, 20 pages at once) and the status of friends on other worlds
        // (slow, the server answers one about every 2.5 s). The pulse icon is the game's per-row status button.
        var statusesButton = Circle(CircleButtonIcon.WavePulse, right - 3 * CircleSize - 4.0f, origin.Y, OnRefreshStatusesClicked);
        statusesButton.TextTooltip = "Refresh all Statuses";
        var refreshButton = Circle(CircleButtonIcon.Refresh, right - 4 * CircleSize - 6.0f, origin.Y, OnRefreshClicked);
        refreshButton.TextTooltip = "Refresh Friends List";
        settingsButton = Circle(CircleButtonIcon.GearCog, right - 5 * CircleSize - 8.0f, origin.Y, OpenSettingsMenu);
        settingsButton.TextTooltip = "Settings";

        // Column headings with separators, like the game's table.
        var headerY = origin.Y + ControlHeight + Gap;
        Heading(FriendView.TextName, origin.X + Columns.NameX, headerY, Columns.NameWidth);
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
            Size = new Vector2(size.X, FooterHeight),
            FontSize = 12,
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            AlignmentType = AlignmentType.Left,
            TextColor = ColorHelper.GetColor(3),
        };
        statusNode.AttachNode(this);

        fetcher.Refreshed += OnRefreshed;
        FriendListItemNode.RightClicked = OnRowRightClicked;
        FriendListItemNode.StatusClicked = OnRowStatusClicked;
        FriendListItemNode.IsStatusPending = fetcher.IsStatusPending;
        Rebuild();
        fetcher.Refresh();
        UpdateStatus();
    }

    protected override void OnFinalize(AtkUnitBase* addon) {
        fetcher.Refreshed -= OnRefreshed;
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
        base.OnFinalize(addon);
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

    private void OnRowRightClicked(FriendEntry friend) {
        if (InternalAddon == null || !GameMenuAllowed) return;
        if (!fetcher.OpenGameMenu(friend.ContentId, InternalAddon->Id)) {
            Services.Log.Warning($"Could not open the friend menu for {friend.Name}; they are no longer in the game's list.");
        }
    }

    private void OnRefreshed(IReadOnlyList<FriendEntry> friends, RefreshStats stats) => Rebuild();

    private void OnRefreshClicked() {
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
        listNode.Options = FriendView.Apply(fetcher.Snapshot, config, search);
        if (resetScroll) listNode.ResetScroll();
        listNode.Update(); // lets each row refresh its status button

        if (filterButton is not null) filterButton.TextTooltip = $"{FriendView.AddonText(FriendView.TextFilterGroups)}: {FriendView.GroupName(config.GroupFilter)}";
        if (sortButton is not null) sortButton.TextTooltip = $"{FriendView.AddonText(FriendView.TextSort)}: {FriendView.SortName(config.Sort)}";
        UpdateStatus();
    }

    private void UpdateStatus() {
        if (statusNode is null) return;

        var friends = fetcher.Snapshot;
        var online = friends.Count(f => f.IsOnline);
        var shown = listNode?.Options.Count ?? friends.Count;
        var requests = friends.Count(f => f.IncomingRequest);
        var summary = (Notice is null ? "" : Notice + " · ")
                      + (requests > 0 ? $"{requests} friend request{(requests == 1 ? "" : "s")} · " : "")
                      + $"{shown}/{friends.Count} shown · {online} online · {FriendView.GroupName(config.GroupFilter)} · {FriendView.SortName(config.Sort)}";

        if (fetcher.IsRefreshing) {
            statusNode.String = $"{summary} · refreshing…";
        }
        else if (fetcher.LastStats is { } stats) {
            var mode = stats.Fallback ? "fallback" : stats.Parallel ? "parallel" : "one by one";
            var crossWorld = fetcher.CrossWorldRequested > 0
                ? $" · other worlds {Math.Min(fetcher.CrossWorldReplies, fetcher.CrossWorldRequested)}/{fetcher.CrossWorldRequested}" + (fetcher.CrossWorldPending > 0 ? $" ({fetcher.CrossWorldPending} left, ~{FormatEta(fetcher.CrossWorldRemaining)})" : "")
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
