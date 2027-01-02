using System;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;

namespace InstantFriends;

/// <summary>Small settings window: Safe Mode or Fast Mode, with what each one sends.</summary>
public sealed unsafe class SettingsAddon(Configuration config) : NativeAddon {
    private static readonly Vector4 SafeColor = new(0.55f, 0.9f, 0.55f, 1.0f);
    private static readonly Vector4 WarningColor = new(1.0f, 0.62f, 0.25f, 1.0f);

    private static readonly string[] SafePoints = [
        "Loads your list like the game: one page at a time",
        "\"Refresh all Statuses\" uses the game's own check",
        "Your list stays on screen while it reloads",
    ];

    private static readonly string[] FastPoints = [
        "Loads every page of your list at once",
        "Checks friends on other worlds one by one",
        "Sends packets the vanilla game doesn't",
    ];

    private const string FastWarning = "Use at your own risk: the server can see these.";
    private const string ConfirmWarning = "Press \"Confirm Fast Mode\" to switch.";
    private const string FastUnavailable = "Off until Instant Friends is updated for this game.";

    private const float HeadingHeight = 24.0f;
    private const float PointHeight = 22.0f;
    private const float RuleHeight = 4.0f;
    private const float ButtonHeight = 28.0f;

    /// <summary>False on an untested game version, where Fast Mode's packets stay off anyway.</summary>
    public bool FastModeAllowed { get; init; } = true;

    /// <summary>Called after the mode changes.</summary>
    public Action? ModeChanged { get; init; }

    private TextNode? modeText;
    private TextNode? warningText;
    private TextButtonNode? safeButton;
    private TextButtonNode? fastButton;
    private bool confirming;

    protected override void OnSetup(AtkUnitBase* addon, Span<AtkValue> atkValueSpan) {
        confirming = false;
        var origin = ContentStartPosition;
        var width = ContentSize.X;
        var height = ContentSize.Y;

        // Four blocks (mode, Safe Mode, Fast Mode, buttons) with the free space shared out between them,
        // so the text fills the window whatever its size.
        var safeHeight = HeadingHeight + SafePoints.Length * PointHeight;
        var fastHeight = HeadingHeight + (FastPoints.Length + 1) * PointHeight;
        var used = HeadingHeight + safeHeight + fastHeight + ButtonHeight + 2 * RuleHeight;
        var gap = Math.Max(4.0f, (height - used) / 6.0f);
        var y = origin.Y;

        modeText = Text(origin.X, ref y, width, HeadingHeight, 16, "");
        y += gap;
        Rule(origin.X, ref y, width);
        y += gap;

        Text(origin.X, ref y, width, HeadingHeight, 15, "Safe Mode (recommended)", SafeColor);
        foreach (var point in SafePoints) Point(origin.X, ref y, width, point);
        y += gap;
        Rule(origin.X, ref y, width);
        y += gap;

        Text(origin.X, ref y, width, HeadingHeight, 15, "Fast Mode", WarningColor);
        foreach (var point in FastPoints) Point(origin.X, ref y, width, point);
        warningText = Text(origin.X + 16.0f, ref y, width - 16.0f, PointHeight, 13,
                           FastModeAllowed ? FastWarning : FastUnavailable, WarningColor);

        var buttonY = origin.Y + height - ButtonHeight;
        var buttonWidth = (width - 8.0f) / 2.0f;
        safeButton = new TextButtonNode {
            Position = new Vector2(origin.X, buttonY),
            Size = new Vector2(buttonWidth, ButtonHeight),
            String = "Use Safe Mode",
            OnClick = () => SetMode(safe: true),
        };
        safeButton.AttachNode(this);

        fastButton = new TextButtonNode {
            Position = new Vector2(origin.X + buttonWidth + 8.0f, buttonY),
            Size = new Vector2(buttonWidth, ButtonHeight),
            String = "Use Fast Mode",
            OnClick = OnFastClicked,
        };
        fastButton.AttachNode(this);

        Refresh();
    }

    protected override void OnFinalize(AtkUnitBase* addon) {
        modeText = null;
        warningText = null;
        safeButton = null;
        fastButton = null;
        base.OnFinalize(addon);
    }

    // Two clicks, so Fast Mode is never one stray click away.
    private void OnFastClicked() {
        if (!confirming) {
            confirming = true;
            Refresh();
            return;
        }
        SetMode(safe: false);
    }

    private void SetMode(bool safe) {
        confirming = false;
        if (config.SafeMode != safe) {
            config.SafeMode = safe;
            config.Save();
            ModeChanged?.Invoke();
        }
        Refresh();
    }

    private void Refresh() {
        if (modeText is not null) {
            modeText.String = config.SafeMode ? "Current mode: Safe Mode" : "Current mode: Fast Mode";
            modeText.TextColor = config.SafeMode ? SafeColor : WarningColor;
        }

        if (warningText is not null && FastModeAllowed) warningText.String = confirming ? ConfirmWarning : FastWarning;

        if (safeButton is not null) safeButton.IsEnabled = !config.SafeMode;
        if (fastButton is not null) {
            fastButton.IsEnabled = config.SafeMode && FastModeAllowed;
            fastButton.String = confirming ? "Confirm Fast Mode" : "Use Fast Mode";
        }
    }

    private void Point(float x, ref float y, float width, string text) {
        var bulletY = y;
        Text(x + 4.0f, ref bulletY, 12.0f, PointHeight, 14, "\u2022");
        Text(x + 16.0f, ref y, width - 16.0f, PointHeight, 14, text);
    }

    private void Rule(float x, ref float y, float width) {
        var rule = new HorizontalLineNode {
            Position = new Vector2(x, y),
            Size = new Vector2(width, RuleHeight),
        };
        rule.AttachNode(this);
        y += RuleHeight;
    }

    private TextNode Text(float x, ref float y, float width, float height, uint size, string text, Vector4? color = null, bool multiLine = false) {
        var node = new TextNode {
            Position = new Vector2(x, y),
            Size = new Vector2(width, height),
            FontSize = size,
            String = text,
            TextColor = color ?? ColorHelper.GetColor(1),
            TextFlags = multiLine ? TextFlags.MultiLine | TextFlags.WordWrap | TextFlags.Emboss : TextFlags.Ellipsis | TextFlags.Emboss,
            AlignmentType = AlignmentType.TopLeft,
        };
        node.AttachNode(this);
        y += height;
        return node;
    }
}
