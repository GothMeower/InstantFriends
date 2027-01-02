# Instant Friends

A Dalamud plugin for FINAL FANTASY XIV: a Social window that looks like the game's own
(built with [KamiToolKit](https://github.com/MidoriKami/KamiToolKit)), with the Party Members, Friend List
and Player Search tabs.

## Modes

- **Safe Mode** (the default, also turned on once for anyone updating): the friend list loads the way the
  game loads it, one page at a time, while the old list stays on screen. "Refresh all Statuses" uses the
  game's own check. A loading bar in the footer shows the progress.
- **Fast Mode** (gear > Current Mode, or `/ifl settings`): asks for all 20 pages at once, about half a
  second for a full list, and checks friends on other worlds one by one. The plugin then sends packets the
  vanilla game doesn't, so use it at your own risk.

## Features

- **Party Members tab**: your party, with the game's own right-click menu.
- **Player Search tab**: results with the game's right-click menu, and a **Search Conditions** window
  with everything the game's has (name, level, languages, Grand Company, online status, jobs, areas). The
  search is the game's own request.
- **Refresh Friends List** (circular arrows).
- **Refresh all Statuses** (pulse icon): checks online status and current world of friends on other
  worlds. A **?** after a location means "not confirmed yet".
- **Per-row pulse button**: checks one friend next, like the game's own button.
- Columns for name, job, location, home world, company and languages; the game's group filter and sorts;
  "online first" and "online only"; search; the game's own right-click menu.
- **Settings (gear)**: Safe Mode or Fast Mode; open this window instead of the game's Friend List.

Commands: `/ifl` toggles the window. `/ifl settings`, `/ifl refresh`, `/ifl statuses`, `/ifl check <name>`,
`/ifl replace on|off`, `/ifl pace <ms>`, `/ifl parallel on|off`.

## Read this before using it

- **Game updates.** It was made for game version `2026.11.25.0000.0000`. On any other version it starts in
  *limited mode* (footer says so): pages load one at a time, no right-click menu, the game's friend list is
  not replaced. Status checks still use the game's own request. `/ifl allowversion` turns everything back
  on for the current version, but if the game changed how the friend list works, that can send malformed
  requests. Better to wait for an updated build.

## Installing

1. In game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, paste this link, tick **Enabled**, then click **+** and **Save**:

   ```
   https://raw.githubusercontent.com/GothMeower/InstantFriends/main/repo.json
   ```

3. Type `/xlplugins`, search for **Instant Friends** and install it. Updates arrive like any other plugin's.

## Building

Needs the .NET 10 SDK and XIVLauncher with Dalamud installed (the SDK finds Dalamud's files there).

```
dotnet build -c Release InstantFriends/InstantFriends.csproj
```

The zip ends up in `InstantFriends/bin/Release/InstantFriends/latest.zip`.
