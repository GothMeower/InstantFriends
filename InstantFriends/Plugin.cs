using System.Linq;
using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using KamiToolKit;

namespace InstantFriends;

public sealed class Plugin : IAsyncDalamudPlugin {
    private const string Command = "/ifl";

    // The game build the packet layouts, struct offsets and event numbers were read from. On any other
    // build those may have moved, so the parts that build packets or write game memory stay off
    // (limited mode) until a new build of the plugin, or /ifl allowversion for someone who accepts the risk.
    private const string TestedGameVersion = "2026.11.25.0000.0000";

    private FriendFetcher? fetcher;
    private FriendListAddon? addon;
    private SettingsAddon? settings;
    private SocialLists? lists;
    private SearchConditionsAddon? searchConditions;
    private readonly SearchConditions conditions = new();
    private GameListRedirect? redirect;
    private Configuration config = new();
    private string gameVersion = "unknown";
    private bool fullFeatures;

    public Plugin(IDalamudPluginInterface pluginInterface) {
        pluginInterface.Create<Services>();
    }

    public async Task LoadAsync(CancellationToken cancellationToken) {
        // Two copies (say the installed one and a dev build) would both hook the friend list, both send its
        // requests, and only the first gets /ifl. Refuse to start; Dalamud shows this as a load error.
        // This copy is still loading, so IsLoaded is false for it.
        if (Services.PluginInterface.InstalledPlugins.Any(p => p.InternalName == Services.PluginInterface.InternalName && p.IsLoaded)) {
            throw new InvalidOperationException("Another copy of Instant Friends is already running. " +
                                                "Disable one copy in /xlplugins, then enable or reload this one.");
        }

        config = Services.PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (config.Upgrade()) config.Save();
        config.Clamp();

        gameVersion = Services.Data.GameData.Repositories.TryGetValue("ffxiv", out var repo) ? repo.Version : "unknown";
        fullFeatures = gameVersion == TestedGameVersion || gameVersion == config.AllowedGameVersion;
        if (!fullFeatures) {
            Services.Log.Warning($"Game version {gameVersion} is not the one Instant Friends was made for ({TestedGameVersion}). " +
                                 "Limited mode: pages load one at a time, no right-click menu, and the game's friend list isn't replaced. " +
                                 "'/ifl allowversion' turns everything on for this version at your own risk.");
        }
        await KamiToolKitLibrary.InitializeAsync(Services.PluginInterface, "Instant Friends");

        await Services.Framework.Run(() => {
            fetcher = new FriendFetcher {
                StatusPace = TimeSpan.FromMilliseconds(config.StatusPaceMs),
                CustomPacketsAllowed = fullFeatures,
                SafeMode = config.SafeMode,
            };
            // Party Members and Player Search tabs: their menus use event layouts read from the exe.
            if (fullFeatures) lists = new SocialLists();
            settings = new SettingsAddon(config) {
                InternalName = "InstantFriendSettings",
                Title = "Instant Friends Settings",
                Subtitle = "",
                Size = new Vector2(440.0f, 400.0f),
                FastModeAllowed = fullFeatures,
                ModeChanged = ApplyMode,
            };
            addon = new FriendListAddon(fetcher, config) {
                InternalName = "InstantFriendList",
                Title = "Friend List",
                Subtitle = "", // just the title, like the game's own window
                Size = new Vector2(820.0f, 674.0f), // 34 of it for the tabs
                SettingsChanged = ApplySettings,
                OpenSettings = () => settings.Open(),
                Lists = lists,
                OpenSearchConditions = () => searchConditions?.Toggle(),
                GameMenuAllowed = fullFeatures,
                Notice = fullFeatures ? null : "Limited mode (game updated)",
            };

            if (lists is not null) {
                searchConditions = new SearchConditionsAddon(conditions, lists) {
                    InternalName = "InstantFriendSearchConditions",
                    Title = "Search Conditions",
                    Subtitle = "",
                    Size = new Vector2(910.0f, 700.0f),
                    Searched = () => addon.ShowSearchResults(),
                };
            }

            // Writes a field of the Social window's agent, so only on the tested version.
            if (fullFeatures) {
                try {
                    redirect = new GameListRedirect(() => addon.Toggle());
                }
                catch (Exception e) {
                    Services.Log.Error(e, "Could not hook the game's friend list; 'open instead of the game's friend list' won't work.");
                }
            }
            ApplySettings();
        }, cancellationToken);

        Services.Commands.AddHandler(Command, new CommandInfo(OnCommand) {
            // Dalamud prints "/ifl → " before the first line; the installer and /help keep the line breaks.
            HelpMessage = "Open or close the Instant Friends list.\n" +
                          "/ifl refresh → Reload the friend list.\n" +
                          "/ifl statuses → Check the status of every friend on another world.\n" +
                          "/ifl settings → Choose Safe Mode (loads like the game, the default) or Fast Mode.\n" +
                          "/ifl parallel on|off → Turn all-at-once page loading on or off (Fast Mode only).\n" +
                          "/ifl replace on|off → Open this list in place of the game's friend list.\n" +
                          "/ifl pace <ms> → Set the time between status checks (default 2800).",
        });
    }

    private void OnCommand(string command, string arguments) {
        var args = arguments.Trim().ToLowerInvariant();
        if (args.StartsWith("check ")) {
            if (fetcher?.CheckNow(arguments.Trim()[6..].Trim()) != true) Services.Log.Warning("No friend with that name.");
            return;
        }

        if (args.StartsWith("pace")) {
            if (int.TryParse(args[4..].Trim(), out var ms) && ms is >= 500 and <= 10000) {
                config.StatusPaceMs = ms;
                config.Save();
                if (fetcher is not null) fetcher.StatusPace = TimeSpan.FromMilliseconds(ms);
            }
            Services.Log.Info($"Other-world status checks go one every {config.StatusPaceMs} ms (set with /ifl pace 500-10000; the server answers about one per 2500 ms).");
            return;
        }

        if (args == "allowversion") {
            config.AllowedGameVersion = gameVersion;
            config.Save();
            Services.Log.Warning($"Full features allowed on game version {gameVersion}. Reload the plugin to apply. " +
                                 "If the game changed how the friend list works, this can send malformed requests to the server.");
            return;
        }

        if (args.StartsWith("dump ")) {
            fetcher?.Dump(arguments.Trim()[5..].Trim());
            return;
        }

        switch (args) {
            case "refresh":
                fetcher?.Refresh();
                break;
            case "settings":
                settings?.Toggle();
                break;
            case "parallel on":
                fetcher!.ParallelEnabled = true;
                Services.Log.Info(fetcher.ParallelEnabled ? "Parallel friend list loading is on."
                                  : config.SafeMode ? "Pages load one at a time in Safe Mode. Switch to Fast Mode in /ifl settings."
                                  : "Parallel loading stays off in limited mode (see /ifl allowversion).");
                break;
            case "parallel off":
                fetcher!.ParallelEnabled = false;
                Services.Log.Info("Parallel friend list loading is off.");
                break;
            case "replace on":
            case "replace off":
                config.ReplaceGameFriendList = args.EndsWith("on");
                config.Save();
                ApplySettings();
                Services.Log.Info($"Instant Friends {(config.ReplaceGameFriendList ? "now opens" : "no longer opens")} in place of the game's friend list.");
                break;
            case "statuses":
                fetcher?.RefreshStatuses();
                break;
            default:
                addon?.Toggle();
                break;
        }
    }

    private void ApplyMode() {
        if (fetcher is not null) fetcher.SafeMode = config.SafeMode;
        Services.Log.Info(config.SafeMode ? "Safe Mode on: the friend list loads the way the game does."
                                          : "Fast Mode on: the plugin sends requests the vanilla game doesn't.");
        addon?.RefreshFooter();
    }

    private void ApplySettings() {
        if (redirect is not null) redirect.Enabled = config.ReplaceGameFriendList;
    }

    public async ValueTask DisposeAsync() {
        Services.Commands.RemoveHandler(Command);
        await Services.Framework.Run(() => redirect?.Dispose());

        if (searchConditions is not null) await searchConditions.DisposeAsync();
        if (settings is not null) await settings.DisposeAsync();
        if (addon is not null) await addon.DisposeAsync();
        await Services.Framework.Run(() => lists?.Dispose());
        await Services.Framework.Run(() => fetcher?.Dispose());

        await KamiToolKitLibrary.DisposeAsync();
    }
}
