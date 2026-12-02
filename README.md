![FireAxe-Ex Logo](FireAxe.GUI/Assets/AppLogo.ico)
# FireAxe-Ex
**English** | **[简体中文](README.zh-Hans.md)**

**Note: This repository's code was modified by AI. Added support for other Source games.**

**[Upstream](https://github.com/AkinaLTS/FireAxe_Alt) | [Original Repository](https://github.com/ktxiaok/FireAxe)**

FireAxe-Ex is an open-source GUI tool for managing addons of Source games. It has the following features:
- Organize addons hierarchically through the concept of groups
- Support downloading workshop items and collections
- Addon enablement state management
- Addon tag management
- Conflict check system (VPK and folder addons)
- Addon priority management
- Addon dependency management
- Addon problem check system
- Support import and export of addons 
- Local VPK files management
- VPK information display
- Workshop item information display
- Support search and filters of addons
- Support reference addons to quickly switch between different play schemes
- ...

![Main Window](Images/MainWindow.png)
![Main Window and Download List Window](Images/MainWindowAndDownloadListWindow.png)
![VPK Conflict List Window](Images/VpkConflictListWindow.png)
# Getting Started
- Before starting, you need to have a directory where addons are stored. (NOTE: This directory is NOT "left4dead2/addons", "left4dead2/addons/workshop", "garrysmod/addons" or "<game>/custom"!)
- Open FireAxe-Ex and click the menu item "File -> Open Directory" to open the directory that stores the addons of the game picked in the Game menu. A library always belongs to exactly one game.
- Click the menu item "Game -> Manage..." to set, for every game, the directory that stores its addons and its install directory. A game appears in the Game menu once it has an addon directory; picking it there switches to it. Games FireAxe-Ex doesn't know yet can be added there too (name, game folder, executable, Steam app id).
- If you have local VPK files, put them into the directory. Then click the menu item "File -> Import" to import them. A folder of loose files is imported as a folder addon; it is mounted as a symbolic link in `<game>/custom` (Garry's Mod: `garrysmod/addons`), and for Left 4 Dead 2 it can only be managed and exported, because `addonlist.txt` understands VPKs only. A `.gma` file is imported as a GMA addon and mounted by Garry's Mod only.
- If you want workshop items, right click to open the context menu and click the menu item "New -> Workshop Addon". Then write the item id. FireAxe-Ex will download files you need automatically.
  - Steam gives no direct download url for the items of most games and serves them through SteamCMD only, some of them only to an account that owns the game: set the SteamCMD executable and, if needed, that account in Settings -> SteamCMD. SteamCMD logs in with the ticket cached on this computer, so log in to SteamCMD once yourself ("steamcmd +login <account>") and complete the Steam Guard verification; FireAxe-Ex never stores the password.
- You can create some groups to organize addons.
- Enable the addons you want and then click the menu item "Operations -> Push" to push the enablement state to the game.
- You can click the check button to keep the status up to date.

# Supported Games
Left 4 Dead 2 is mounted through `left4dead2/addons` and `addonlist.txt`; Garry's Mod is mounted by creating symbolic links inside `garrysmod/addons` (its engine reads no VPKs, so folder addons are mounted as folder links and GMA addons as `.gma` links inside subdirectories, and a workshop item downloads as a `.gma` archive, including the LZMA-compressed `*_legacy.bin` some items ship as); every other game is mounted by creating symbolic links directly inside `<game>/custom`, which the engine scans on startup. Supported: Half-Life 2 (Deathmatch), Team Fortress 2, Portal, Portal 2, Counter-Strike: Source, Day of Defeat: Source. A game that isn't listed can be added in "Game -> Manage...".

A library's game is stored in the `.addonroot` file. Opening a directory that already belongs to another game asks whether to open it as that game instead; a new library belongs to the current game. Switching games is done in the Game menu, which lists every game that has an addon directory.

# Questions and Answers
## Why can't I see my addons in the game?
Please ensure that your addon itself is enabled and all groups containing the addon are enabled. Ensure you have clicked the push button.
If the game is already running before the push, you need to refresh the addons in the game menu after the push.

## What's the best way to migrate my subscribed Workshop addons to FireAxe-Ex?
You can use the Workshop VPK Finder in the Tools menu.

## Do I need to unsubscribe from the Workshop addons after migration?
Yes. FireAxe-Ex will not manage the subscribed Workshop addons.

## How to troubleshoot push failures?
Please ensure your file system is NTFS or any other file system capable of creating symbolic links.

## How does the priority system work?
For files with identical names existing across multiple VPKs, the game will ultimately load the one with the highest priority.
Each addon has its own individual priority and a global priority.
The global priority is the sum of the addon's own priority and the priorities of all groups containing the addon.
It is the global priority that ultimately takes effect.
For example, if you want to add a collection of new addons and override the current addons, you can place these addons into a group and assign the group a higher priority.

## How do I use reference addons?
A reference addon is a reference to another addon, with its own enablement state and priority.
For example, you can create reference addons based on a collection of addons, which essentially configures another play scheme and allows for quick switching between different schemes.

## What's the purpose of importing/exporting .addonroot files?
.addonroot is a file format used by FireAxe-Ex to store addon information (such as enablement state, Workshop ID, etc.).
For example, you can export a collection of Workshop addons as an .addonroot file and share it with friends.
Your friend can then import this file to get all the addons you exported just by a one click.

# License
Apache-2.0 license
