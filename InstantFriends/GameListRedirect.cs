using System;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace InstantFriends;

/// <summary>
/// Opens Instant Friends whenever the game would show its own friend list, while the setting is on.
/// </summary>
/// <remarks>
/// Every way into the game's friend list (Social window tab, keybind, main menu, /friendlist) ends in
/// AgentFriendlist's Show (vtable slot 3, 0x14051D7B0 in 2026.11.25). That Show also starts the game's own,
/// one-page-at-a-time list request, so skipping it saves that traffic too. When the Social window was what
/// asked (its Friend List tab), it is closed and set back to its first tab (Party Members); otherwise it
/// would remember the Friend List tab and every later Social open would come here.
/// </remarks>
public sealed unsafe class GameListRedirect : IDisposable {
    private const int SocialTabOffset = 0x28;  // AgentSocial: current tab, 0 Party Members, 1 Friend List, 2 Player Search
    private const int PartyMembersTab = 0;     // tab -> agent table at 0x1428BCD00: 61 PartyMember, 59 Friendlist, 63 Search

    private delegate void ShowDelegate(AgentInterface* agent);

    private readonly Hook<ShowDelegate> showHook;
    private readonly Action open;

    public bool Enabled { get; set; }
    private bool disposed;

    public GameListRedirect(Action open) {
        this.open = open;
        var agent = AgentFriendlist.Instance();
        if (agent == null) throw new InvalidOperationException("AgentFriendlist is not available.");

        var show = (*(nint**)agent)[3];
        showHook = Services.GameInterop.HookFromAddress<ShowDelegate>(show, ShowDetour);
        showHook.Enable();
    }

    public void Dispose() {
        disposed = true;
        showHook.Dispose();
    }

    private void ShowDetour(AgentInterface* agent) {
        if (!Enabled) {
            showHook.Original(agent);
            return;
        }

        try {
            // Not from inside the game's call: the Social window may still be in the middle of opening.
            Services.Framework.RunOnTick(() => {
                if (disposed) return; // the plugin was unloaded in between
                CloseSocialWindow();
                open();
            });
        }
        catch (Exception e) {
            Services.Log.Error(e, "Could not open Instant Friends in place of the game's friend list.");
            showHook.Original(agent);
        }
    }

    private static void CloseSocialWindow() {
        var social = AgentModule.Instance()->GetAgentByInternalId(AgentId.Social);
        if (social == null) return;
        *(int*)((byte*)social + SocialTabOffset) = PartyMembersTab;
        if (social->IsAgentActive()) social->Hide();
    }
}
