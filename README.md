# Instant Friends

A Dalamud plugin for FINAL FANTASY XIV: a friend list window that looks like the game's own
(built with [KamiToolKit](https://github.com/MidoriKami/KamiToolKit)) and loads all 20 pages of a full
friend list in about half a second instead of one page after another.

## Features

- **Refresh Friends List** (circular arrows): loads every page at once.
- **Refresh all Statuses** (pulse icon): checks online status and current world of friends on other
  worlds. The server answers about one check every 2.5 s, so a full list of 189 takes about 9 minutes;
  friends shown online are checked first. A **?** after a location means "not confirmed yet".
- **Per-row pulse button**: checks one friend next, like the game's own button.
- Columns for name, job, location, home world, company and languages; the game's group filter and sorts;
  "online first" and "online only"; search; the game's own right-click menu.
- **Settings (gear)**: open this window instead of the game's Friend List.

Commands: `/ifl` toggles the window. `/ifl refresh`, `/ifl statuses`, `/ifl check <name>`,
`/ifl replace on|off`, `/ifl pace <ms>`, `/ifl parallel on|off`.

## Read this before using it

- **Not an official plugin and against Dalamud's plugin rules.** Loading the pages in parallel and
  checking every friend's status sends requests the unmodified game would not send in that pattern.
  Square Enix can see that traffic. Any risk to your account is yours.
- **Game updates.** It was made for game version `2026.11.25.0000.0000`. On any other version it starts in
  *safe mode* (footer says so): pages load one at a time, no right-click menu, the game's friend list is
  not replaced. Status checks still use the game's own request. `/ifl allowversion` turns everything back
  on for the current version, but if the game changed how the friend list works, that can send malformed
  requests. Better to wait for an updated build.

## Installing

1. Get `latest.zip` from the Releases page (or build it, below) and unzip it to a folder of your own.
2. In game: `/xlsettings` > Experimental > Dev Plugin Locations, add the full path to that folder, save.
3. `/xlplugins` > Dev Tools > Installed Dev Plugins, enable **Instant Friends**.

## Building

Needs the .NET 10 SDK and XIVLauncher with Dalamud installed (the SDK finds Dalamud's files there).

```
dotnet build -c Release InstantFriends/InstantFriends.csproj
```

The zip ends up in `InstantFriends/bin/Release/InstantFriends/latest.zip`.
