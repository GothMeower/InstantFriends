using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using Lumina.Text.ReadOnly;

namespace InstantFriends;

/// <summary>
/// The Search Conditions window, as in the game: name, level, languages, Grand Company, online status, jobs
/// and areas. Search sends the game's own request (see <see cref="SocialLists.StartSearch"/>).
/// </summary>
public sealed unsafe class SearchConditionsAddon(SearchConditions conditions, SocialLists lists) : NativeAddon {
    private const float Line = 20.0f;
    private const float HeadingLine = 24.0f;
    private const float ColumnGap = 16.0f;
    private const float LeftWidth = 230.0f;
    private const float JobsWidth = 246.0f;
    private const float JobColumnWidth = 82.0f;
    private const float AreaColumnWidth = 190.0f;
    private const float ButtonHeight = 28.0f;
    private const float IconSize = 20.0f;

    private static readonly string[] LanguageNames = ["Japanese", "English", "German", "French"];

    /// <summary>Called after a search went out, e.g. to show the Player Search tab.</summary>
    public Action? Searched { get; init; }

    private readonly List<(byte Job, CheckboxNode Box)> jobBoxes = [];
    private readonly List<(SearchData.Region Region, CheckboxNode Box)> regionBoxes = [];
    private readonly List<(ushort Area, CheckboxNode Box)> areaBoxes = [];
    private TextInputNode? nameInput;
    private NumericInputNode? levelMin;
    private NumericInputNode? levelMax;
    private TextNode? messageText;

    protected override void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValueSpan) {
        jobBoxes.Clear();
        regionBoxes.Clear();
        areaBoxes.Clear();

        var origin = ContentStartPosition;
        var size = ContentSize;

        BuildLeftColumn(origin.X, origin.Y);
        BuildJobs(origin.X + LeftWidth + ColumnGap, origin.Y);
        BuildAreas(origin.X + LeftWidth + ColumnGap + JobsWidth + ColumnGap, origin.Y);

        // Bottom row: message on the left, Reset and Search on the right.
        var buttonY = origin.Y + size.Y - ButtonHeight;
        messageText = new TextNode {
            Position = new Vector2(origin.X, buttonY),
            Size = new Vector2(size.X - 2 * 130.0f - 16.0f, ButtonHeight),
            FontSize = 12,
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            AlignmentType = AlignmentType.Left,
            TextColor = ColorHelper.GetColor(3),
        };
        messageText.AttachNode(this);

        var reset = new TextButtonNode {
            Position = new Vector2(origin.X + size.X - 2 * 130.0f - 8.0f, buttonY),
            Size = new Vector2(130.0f, ButtonHeight),
            String = "Reset",
            OnClick = OnResetClicked,
        };
        reset.AttachNode(this);

        var search = new TextButtonNode {
            Position = new Vector2(origin.X + size.X - 130.0f, buttonY),
            Size = new Vector2(130.0f, ButtonHeight),
            String = "Search",
            OnClick = OnSearchClicked,
        };
        search.AttachNode(this);
    }

    protected override void OnFinalize(AtkUnitBase* addon) {
        jobBoxes.Clear();
        regionBoxes.Clear();
        areaBoxes.Clear();
        nameInput = null;
        levelMin = null;
        levelMax = null;
        messageText = null;
        base.OnFinalize(addon);
    }

    private void BuildLeftColumn(float x, float y) {
        Heading(x, ref y, LeftWidth, FriendView.AddonText(FriendView.TextName));
        nameInput = new TextInputNode {
            Position = new Vector2(x, y),
            Size = new Vector2(LeftWidth, 28.0f),
            MaxCharacters = SearchConditions.MaxNameLength,
            PlaceholderString = "Any name",
            OnInputReceived = text => conditions.Name = text.ExtractText(),
        };
        nameInput.AttachNode(this);
        nameInput.SetValueSilent(conditions.Name);
        y += 34.0f;

        Heading(x, ref y, LeftWidth, "Level");
        levelMin = new NumericInputNode {
            Position = new Vector2(x, y),
            Size = new Vector2(100.0f, 28.0f),
            Min = 1,
            Max = SearchConditions.LevelCap,
            Value = conditions.LevelMin,
            OnValueUpdate = value => conditions.LevelMin = value,
        };
        levelMin.AttachNode(this);
        var dash = new TextNode {
            Position = new Vector2(x + 100.0f, y),
            Size = new Vector2(30.0f, 28.0f),
            String = "-",
            AlignmentType = AlignmentType.Center,
            TextColor = ColorHelper.GetColor(1),
        };
        dash.AttachNode(this);
        levelMax = new NumericInputNode {
            Position = new Vector2(x + 130.0f, y),
            Size = new Vector2(100.0f, 28.0f),
            Min = 1,
            Max = SearchConditions.LevelCap,
            Value = conditions.LevelMax,
            OnValueUpdate = value => conditions.LevelMax = value,
        };
        levelMax.AttachNode(this);
        y += 34.0f;

        Heading(x, ref y, LeftWidth, FriendView.AddonText(FriendView.TextLang));
        for (var i = 0; i < LanguageNames.Length; i++) {
            var bit = (byte)(1 << i);
            Checkbox(x + (i % 2) * (LeftWidth / 2), y + (i / 2) * Line, LeftWidth / 2, LanguageNames[i],
                     (conditions.Languages & bit) != 0,
                     on => conditions.Languages = on ? (byte)(conditions.Languages | bit) : (byte)(conditions.Languages & ~bit));
        }
        y += 2 * Line + 6.0f;

        Heading(x, ref y, LeftWidth, FriendView.AddonText(FriendView.TextCompany));
        for (byte gc = 1; gc <= 3; gc++) {
            var id = gc;
            Checkbox(x, y, LeftWidth, SearchData.GrandCompanyName(id), conditions.GrandCompanies.Contains(id),
                     on => { if (on) conditions.GrandCompanies.Add(id); else conditions.GrandCompanies.Remove(id); });
            y += Line;
        }
        y += 6.0f;

        Heading(x, ref y, LeftWidth, "Online Status");
        foreach (var status in SearchData.StatusOrder) {
            var id = status;
            var icon = new IconImageNode {
                Position = new Vector2(x, y + 1.0f),
                Size = new Vector2(IconSize, IconSize),
                IconId = FriendView.StatusIconOf(id),
                FitTexture = true,
            };
            icon.AttachNode(this);
            Checkbox(x + IconSize + 2.0f, y, LeftWidth - IconSize - 2.0f, FriendView.StatusName(id), conditions.Statuses.Contains(id),
                     on => { if (on) conditions.Statuses.Add(id); else conditions.Statuses.Remove(id); });
            y += Line;
        }
    }

    private void BuildJobs(float x, float y) {
        Heading(x, ref y, JobsWidth, FriendView.AddonText(FriendView.TextClassJob));

        var all = SmallButton(x, y, "All", () => SetAllJobs(true));
        var none = SmallButton(x + 64.0f, y, "None", () => SetAllJobs(false));
        _ = all;
        _ = none;
        y += 30.0f;

        // Three columns, filled top to bottom in the game's order.
        var perColumn = (SearchData.JobOrder.Length + 2) / 3;
        for (var i = 0; i < SearchData.JobOrder.Length; i++) {
            var job = SearchData.JobOrder[i];
            var cx = x + (i / perColumn) * JobColumnWidth;
            var cy = y + (i % perColumn) * Line;
            var icon = new IconImageNode {
                Position = new Vector2(cx, cy + 1.0f),
                Size = new Vector2(IconSize, IconSize),
                IconId = (uint)(SearchData.JobIconBase + job),
                FitTexture = true,
            };
            icon.AttachNode(this);
            var box = Checkbox(cx + IconSize + 2.0f, cy, JobColumnWidth - IconSize - 2.0f, SearchData.JobAbbreviation(job),
                               conditions.Jobs.Contains(job),
                               on => { if (on) conditions.Jobs.Add(job); else conditions.Jobs.Remove(job); });
            jobBoxes.Add((job, box));
        }
    }

    private void BuildAreas(float x, float y) {
        Heading(x, ref y, 2 * AreaColumnWidth, "Area");
        var note = new TextNode {
            Position = new Vector2(x, y),
            Size = new Vector2(2 * AreaColumnWidth, 18.0f),
            String = "None ticked searches every area.",
            FontSize = 11,
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            AlignmentType = AlignmentType.Left,
            TextColor = ColorHelper.GetColor(3),
        };
        note.AttachNode(this);
        y += 20.0f;

        // Regions in two columns, each region's areas indented under it, in the game's order.
        var regions = SearchData.Regions;
        var lines = regions.Sum(r => 1 + r.Areas.Count);
        var used = 0;
        var top = y;
        var column = 0;
        foreach (var region in regions) {
            if (column == 0 && used > 0 && used + 1 + region.Areas.Count > (lines + 1) / 2) {
                column = 1;
                y = top;
            }
            var cx = x + column * AreaColumnWidth;

            var regionBox = Checkbox(cx, y, AreaColumnWidth, region.Name,
                                     region.Areas.All(a => conditions.Areas.Contains(a.Id)),
                                     on => SetRegion(region, on));
            regionBox.TextColor = ColorHelper.GetColor(2);
            regionBoxes.Add((region, regionBox));
            y += Line;

            foreach (var area in region.Areas) {
                var id = area.Id;
                var box = Checkbox(cx + 18.0f, y, AreaColumnWidth - 18.0f, area.Name, conditions.Areas.Contains(id), on => {
                    if (on) conditions.Areas.Add(id); else conditions.Areas.Remove(id);
                    UpdateRegionBoxes();
                });
                areaBoxes.Add((id, box));
                y += Line;
            }
            used += 1 + region.Areas.Count;
        }
    }

    private void SetAllJobs(bool on) {
        conditions.Jobs.Clear();
        if (on) conditions.Jobs.UnionWith(SearchData.JobOrder);
        foreach (var (job, box) in jobBoxes) box.SetValueSilent(conditions.Jobs.Contains(job));
    }

    private void SetRegion(SearchData.Region region, bool on) {
        foreach (var area in region.Areas) {
            if (on) conditions.Areas.Add(area.Id); else conditions.Areas.Remove(area.Id);
        }
        foreach (var (id, box) in areaBoxes) box.SetValueSilent(conditions.Areas.Contains(id));
    }

    private void UpdateRegionBoxes() {
        foreach (var (region, box) in regionBoxes) box.SetValueSilent(region.Areas.All(a => conditions.Areas.Contains(a.Id)));
    }

    private void OnResetClicked() {
        conditions.Reset();
        // Rebuild every control from the reset conditions.
        Close();
        Services.Framework.RunOnTick(Open);
    }

    private void OnSearchClicked() {
        if (conditions.Jobs.Count == 0) {
            ShowMessage("Tick at least one class or job.");
            return;
        }
        if (conditions.Languages == 0) {
            ShowMessage("Tick at least one language.");
            return;
        }

        var error = lists.StartSearch(conditions);
        if (error is not null) {
            ShowMessage(error);
            return;
        }
        Searched?.Invoke();
        Close();
    }

    private void ShowMessage(string text) {
        if (messageText is not null) messageText.String = text;
    }

    private void Heading(float x, ref float y, float width, string text) {
        var node = new TextNode {
            Position = new Vector2(x, y),
            Size = new Vector2(width, HeadingLine),
            String = text,
            FontSize = 13,
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            AlignmentType = AlignmentType.Left,
            TextColor = ColorHelper.GetColor(2),
        };
        node.AttachNode(this);
        y += HeadingLine;
    }

    private CheckboxNode Checkbox(float x, float y, float width, string label, bool isChecked, Action<bool> onChecked) {
        var box = new CheckboxNode {
            Position = new Vector2(x, y),
            Size = new Vector2(width, Line - 2.0f),
            String = label,
            IsChecked = isChecked,
            OnChecked = onChecked,
        };
        box.AttachNode(this);
        return box;
    }

    private TextButtonNode SmallButton(float x, float y, string label, Action onClick) {
        var button = new TextButtonNode {
            Position = new Vector2(x, y),
            Size = new Vector2(60.0f, 24.0f),
            String = label,
            OnClick = onClick,
        };
        button.AttachNode(this);
        return button;
    }
}
