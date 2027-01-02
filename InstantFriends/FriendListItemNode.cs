using System;
using System.Numerics;
using KamiToolKit.Core.Extensions;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.UI;
using KamiToolKit.Core.Enums;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using Lumina.Text;
using Lumina.Text.ReadOnly;

namespace InstantFriends;

/// <summary>One table row, laid out like the game's friend list: status, name, job, location, company, language.</summary>
public sealed unsafe class FriendListItemNode : ListItemNode<FriendEntry>, IListItemNode {
    public static float ItemHeight => 24.0f;

    /// <summary>Raised when a row is right-clicked; the window opens the game's friend menu for it.</summary>
    public static Action<FriendEntry>? RightClicked { get; set; }
    public static Action<FriendEntry>? StatusClicked { get; set; }
    public static Func<ulong, bool>? IsStatusPending { get; set; }

    private static readonly Vector4 OnlineColor = ColorHelper.GetColor(1);
    private static readonly Vector4 DimColor = ColorHelper.GetColor(3);
    private static readonly Vector4 LangOn = new(0.95f, 0.85f, 0.55f, 1.0f);
    private static readonly Vector4 LangOff = new(0.45f, 0.45f, 0.45f, 1.0f);
    private static readonly Vector4 RequestColor = new(1.0f, 0.82f, 0.35f, 1.0f); // a request waiting for you

    // Icon ids the game's row filler uses (InfoProxyCommonList 0x14095AE50).
    private const uint JobIconBase = 62000;
    private const uint GrandCompanyIconBase = 60870;
    private const uint OnlineIcon = 61505; // OnlineStatus row 47, drawn faded for offline friends

    private readonly CircleButtonNode statusButton;
    private readonly IconImageNode statusIcon;
    private readonly IconImageNode sproutIcon;
    private readonly TextNode nameText;
    private readonly IconImageNode jobIcon;
    private readonly IconImageNode companyIcon;
    private readonly TextNode locationText;
    private readonly TextNode homeText;
    private readonly TextNode companyText;
    private readonly TextNode langText;

    public FriendListItemNode() {
        // The game's "Retrieve online status for friends on other Worlds" button (SocialList.uld uses this
        // CircleButtons part for it), left of the online icon, on rows for friends on other worlds.
        statusButton = new CircleButtonNode {
            Icon = CircleButtonIcon.WavePulse,
            TextTooltip = FriendView.AddonText(FriendView.TextRetrieveStatus),
            OnClick = () => {
                // The button greys out at once and a disabled button never gets MouseOut, so the tooltip would stay.
                statusButton!.HideTooltip();
                if (ItemData is { } f) StatusClicked?.Invoke(f);
            },
        };
        statusButton.AttachNode(this);

        statusIcon = new IconImageNode { FitTexture = true };
        statusIcon.AttachNode(this);
        sproutIcon = new IconImageNode { FitTexture = true, IsVisible = false };
        sproutIcon.AttachNode(this);

        nameText = MakeText(14);
        jobIcon = new IconImageNode { FitTexture = true };
        jobIcon.AttachNode(this);
        companyIcon = new IconImageNode { FitTexture = true };
        companyIcon.AttachNode(this);
        locationText = MakeText(13);
        homeText = MakeText(13);
        companyText = MakeText(13);
        langText = MakeText(13);

        AddEvent(AtkEventType.MouseClick, OnMouseClick);
    }

    private void OnMouseClick(AtkEventListener* listener, AtkEventType type, int param, AtkEvent* atkEvent, AtkEventData* data) {
        if (data == null || !(*data).IsRightClick || ItemData is not { } friend) return;
        RightClicked?.Invoke(friend);
    }

    private TextNode MakeText(uint size) {
        var node = new TextNode {
            TextFlags = TextFlags.Ellipsis | TextFlags.Emboss,
            FontSize = size,
            AlignmentType = AlignmentType.Left,
        };
        node.AttachNode(this);
        return node;
    }

    protected override void SetNodeData(FriendEntry friend) {
        var online = friend.IsOnline;
        var textColor = friend.IncomingRequest ? RequestColor : online ? OnlineColor : DimColor;

        // Online status sits on the left, where the game draws it: AFK, Busy, Party Leader and so on.
        // The sprout gets its own icon by the name, so it is left out here, as the game's lists can do too
        // (the row filler 0x14095AE50 can pass Mentor and New Adventurer as excluded bits).
        var sprout = online && (friend.Status & (1ul << (int)FriendView.StatusNewAdventurer)) != 0;
        var statusId = online ? FriendView.StatusId(friend.Status, sprout ? 1ul << (int)FriendView.StatusNewAdventurer : 0) : FriendView.StatusOffline;
        var status = online ? FriendView.StatusIconOf(statusId) : OnlineIcon;
        if (friend.PendingRequest) {
            // The game shows its "waiting for approval" icon on both kinds of request.
            statusId = FriendView.StatusAwaitingApproval;
            status = FriendView.StatusIconOf(statusId);
        }
        statusIcon.IsVisible = status != 0;
        statusIcon.IconId = status;
        statusIcon.Alpha = online || friend.PendingRequest ? 1.0f : 0.3f;
        statusIcon.TextTooltip = !statusIcon.IsVisible ? ""
            : friend.IncomingRequest ? "Friend request: right-click to accept or decline"
            : FriendView.StatusName(statusId);

        sproutIcon.IsVisible = sprout && !friend.PendingRequest;
        if (sproutIcon.IsVisible) sproutIcon.IconId = FriendView.StatusIconOf(FriendView.StatusNewAdventurer);
        sproutIcon.TextTooltip = sproutIcon.IsVisible ? FriendView.StatusName(FriendView.StatusNewAdventurer) : "";

        // On every friend, not only other worlds as in the game: the list only reloads on request, so a friend
        // it puts on your world may have left since, and this is how to find out without a reload.
        // Friends only: party members and search results come with a fresh status.
        statusButton.IsVisible = !friend.PendingRequest && friend.Source == SocialList.Friends;
        UpdateStatusButton();

        nameText.String = friend.Name;
        nameText.TextColor = textColor;

        // The server only sends a job for friends on your world; the game shows nothing otherwise too.
        jobIcon.IsVisible = online && friend.Job != 0;
        if (jobIcon.IsVisible) jobIcon.IconId = JobIconBase + friend.Job;

        companyIcon.IsVisible = friend.GrandCompany is > 0 and < 4;
        if (companyIcon.IsVisible) companyIcon.IconId = GrandCompanyIconBase + friend.GrandCompany;

        // "?" marks a friend on another world whose status no reply has confirmed yet.
        var unconfirmed = friend.OnOtherWorld && !friend.Checked && !friend.PendingRequest;
        if (unconfirmed) statusIcon.TextTooltip = FriendView.AddonText(FriendView.TextStatusUnknown);
        locationText.String = unconfirmed ? Location(friend) + " ?" : Location(friend);
        locationText.TextColor = textColor;

        homeText.String = friend.PendingRequest ? "" : FriendView.WorldName(friend.HomeWorld);
        homeText.TextColor = textColor;

        companyText.String = friend.FcTag.Length > 0 ? friend.FcTag : "--";
        companyText.TextColor = textColor;

        langText.String = Languages(friend.Languages);

        LayoutLocation();
        LayoutName();
    }

    private void LayoutName() {
        var indent = sproutIcon.IsVisible ? Columns.SproutSize + Columns.SproutGap : 0.0f;
        Place(nameText, Columns.NameX + indent, Columns.NameWidth - indent);
    }

    // SetNodeData only runs when the row's data changes; a check being queued or answered doesn't change it.
    public override void Update() => UpdateStatusButton();

    private void UpdateStatusButton() {
        if (ItemData is not { } friend) return;
        var enabled = IsStatusPending?.Invoke(friend.ContentId) != true; // greyed while queued
        if (statusButton.IsEnabled == enabled) return;
        if (!enabled) statusButton.HideTooltip(); // same reason as in OnClick
        statusButton.IsEnabled = enabled;
    }

    protected override void OnSizeChanged() {
        base.OnSizeChanged();

        var mid = Height / 2.0f;
        statusButton.Size = new Vector2(Columns.StatusButtonSize, Columns.StatusButtonSize);
        statusButton.Position = new Vector2(Columns.StatusButtonX, mid - Columns.StatusButtonSize / 2.0f);

        statusIcon.Size = new Vector2(Columns.StatusSize, Columns.StatusSize);
        statusIcon.Position = new Vector2(Columns.StatusX, mid - Columns.StatusSize / 2.0f);

        sproutIcon.Size = new Vector2(Columns.SproutSize, Columns.SproutSize);
        sproutIcon.Position = new Vector2(Columns.NameX, mid - Columns.SproutSize / 2.0f);
        LayoutName();

        jobIcon.Size = new Vector2(22.0f, 22.0f);
        jobIcon.Position = new Vector2(Columns.JobX + 4.0f, mid - 11.0f);

        companyIcon.Size = new Vector2(20.0f, 20.0f);
        companyIcon.Position = new Vector2(Columns.LocationX, mid - 10.0f);
        LayoutLocation();

        Place(homeText, Columns.HomeX, Columns.HomeWidth);
        Place(companyText, Columns.CompanyX, Columns.CompanyWidth);
        Place(langText, Columns.LangX, Columns.LangWidth);
    }

    private void LayoutLocation() {
        var indent = companyIcon.IsVisible ? 24.0f : 0.0f;
        Place(locationText, Columns.LocationX + indent, Columns.LocationWidth - indent);
    }

    private void Place(TextNode node, float x, float width) {
        node.Position = new Vector2(x, 0.0f);
        node.Size = new Vector2(width, Height);
    }

    private static string Location(FriendEntry friend) {
        if (friend.IncomingRequest) return "Wants to be your friend (right-click)";
        if (friend.PendingRequest) return "Friend request sent";

        // Home world has its own column now, so this is only where they are.
        if (!friend.IsOnline) return "--";

        // The game shows no zone for friends on another world (row filler 0x14095AE50).
        var zone = friend.OnOtherWorld ? "" : FriendView.ZoneName(friend.Location);
        if (zone.Length > 0) return zone;

        // On another world the server sends no zone, only the world they are on.
        var current = FriendView.WorldName(friend.CurrentWorld);
        return current.Length > 0 ? current : FriendView.WorldName(friend.HomeWorld);
    }

    // "JEDF" like the game's Lang. column, with the friend's languages lit.
    private static ReadOnlySeString Languages(byte mask) {
        if (mask == 0) return new ReadOnlySeString("--"u8.ToArray());

        var builder = new SeStringBuilder();
        foreach (var (bit, letter) in new[] { (1, "J"), (2, "E"), (4, "D"), (8, "F") }) {
            builder.PushColorRgba((mask & bit) != 0 ? LangOn : LangOff);
            builder.Append(letter);
            builder.PopColor();
        }
        return builder.ToReadOnlySeString();
    }
}
