# Unreleased
- add: groups (directories) always sort before addons in the addon list; Settings -> User Interface has a switch for it, on by default
- fix: a Garry's Mod workshop item Steam serves over a direct url as a legacy payload (an LZMA-compressed `.gma`, `*_legacy.bin`) stayed a `.vpk` file that no engine mounts; the payload is now decompressed into its `.gma` archive, and a `.vpk` record whose file is not a VPK — the state an earlier version left behind — makes the item download again
- add: workshop items Steam only serves through SteamCMD are downloaded with SteamCMD: when the web api returns no direct download url, FireAxe runs `steamcmd +login <account> +workshop_download_item <appid> <id>`; the SteamCMD executable and the account are configured in Settings -> SteamCMD (an empty account name logs in anonymously, which some games refuse). The password is never stored: SteamCMD logs in with the ticket cached on this computer, so the user logs in to SteamCMD once himself and completes the Steam Guard verification; Steam Guard codes Steam still demands during a download are asked in a dialog, and a missing cached login is reported with that instruction instead of hanging
- add: a SteamCMD download appears in the download list like any other download, with the bytes SteamCMD has written so far and the item size from the web api; it can be cancelled (SteamCMD is killed), while pause is not offered because SteamCMD can't pause
- add: a workshop item whose payload is not a single VPK is stored in the addon directory as a folder of loose files and mounted in `<game>/custom` like a folder addon; the download check, the conflict check and the file size treat it like any other addon (the workshop items of every game except Left 4 Dead 2 are stored this way)
- add: addons of every supported Source game can be managed, not only Left 4 Dead 2: a library now belongs to one game (chosen when the library is opened, stored in the .addonroot file) and knows where that game keeps its files
- add: supported games: Half-Life 2 (and Deathmatch), Team Fortress 2, Portal, Portal 2, Counter-Strike: Source, Day of Defeat: Source
- add: for every game except Left 4 Dead 2, pushing creates symbolic links directly in `<game>/custom`; the engine sorts that folder alphabetically and takes the first matching search path, so the link name carries an inverted zero-padded priority
- add: folder addons (a directory of loose files) are imported, managed, conflict checked, exported and pushed: the engine mounts a subfolder of `custom` exactly like a VPK
- fix: the conflict check only looked at VPK addons, so a folder addon overlapping a VPK or another folder addon was never reported; it now compares the files of every addon the current game can mount, and paths compare case-insensitively
- fix: the custom launch options lost their only control when the game path moved to Game -> Manage...; they are back there, now per game, and the old global value stays Left 4 Dead 2's
- fix: pushing to `custom` clamped the priority into 0..9999 before encoding it in the link name, so distinct priorities outside that range tied; the rank is now dense, which keeps the order exact and the name four digits wide
- add: an addon the current game's publisher can't mount is reported as an unsupported addon problem instead of being silently skipped when pushing
- change: the Game -> Manage... window puts the install directory and the library directory of the selected game first, above the descriptive game fields (name, game folder, executable, Steam app id)
- change: opening a directory now asks for the game first and for the addon directory second; opening a directory that belongs to another game asks whether to open it as that game
- add: the Game menu lists every game that has a library directory; picking one switches to that game's directory
- add: new window Game -> Manage..., the first item of the Game menu: the game names on the left and the settings of the selected game on the right (name, game folder, executable, Steam app id, library directory, install directory, custom launch options); a game FireAxe doesn't know is added and edited right there, and the name, game folder, executable and app id of a built-in game can be changed too
- change: opening a directory no longer asks for the game in a separate dialog; a new library belongs to the current game, and a directory that already belongs to another game asks whether to open it as that game
- add: every game has its own install directory; Left 4 Dead 2 keeps using the old setting so existing settings files still load
- fix: pushing reported success even when a link could not be created, leaving the addon unmounted; the failed addons are now listed
- change: the Steam library list (steamapps/libraryfolders.vdf) is used to find game installations instead of guessing `<drive>/SteamLibrary`
- change: the workshop item check compares the item's consumer app id against the library's game instead of a hardcoded Left 4 Dead 2 id
- change: the VPK conflict ignore list is per game; the exported Half-Life 2 vanilla file list is only applied to Half-Life 2 family games
- change: the replacement overview is only offered for Left 4 Dead 2
- fix: multi-part VPKs keep their `_dir.vpk` suffix and chunk numbering when linked into `custom`, so the engine can still resolve the chunks
- fix: a SteamCMD download could fail with "(Failure)" for an item whose content FireAxe had already imported: SteamCMD keeps its own record of the imported items, and with their directories deleted it took the missing files for chunks it could reuse and cancelled the whole download ("Missing game files"); the record now goes away together with the directory, and the records of items whose directory is gone are dropped before every download, so an existing installation repairs itself
- fix: a workshop addon whose recorded payload name does not end in `.vpk` was treated as loaded, so it was never downloaded again and failed every check with an access denied exception; such a record now counts as a missing payload and is fetched again, and a path that is a directory is no longer read as a VPK
# v0.7.6
- add: new window: Replacement Overview (Tools -> Replacement Overview). It shows, for every weapon, melee weapon, throwable/healing item, common infected and special infected slot, which addons replace it, whether they are enabled, which one takes effect, and which slots are still vanilla
- add: the Replacement Overview detects texture-only replacements (material files without a model) and texture-only melee weapon skins
- fix: closing a directory could leave addon nodes undisposed because the addon list was modified while being enumerated
# v0.7.5
- fix: the launch options configured in Steam could not be read after a Steam update (the config file now contains json-like values)
- add: new setting: custom launch options (when set, they are used instead of the launch options configured in Steam)
- add: when the launch options can't be read, the user can choose whether to still run the game
- add: settings to control download speed (parallel chunked download, chunk count, max concurrent downloads)
# v0.7.4
- fix: workshop item downloads fail when importing a large collection (reduce download concurrency)
- fix: a workshop collection is no longer treated as a downloadable addon (it was downloaded as an image file)
- fix: an empty download url now produces an explicit download failed problem
- add: a hint is shown when a copied workshop link points to a collection instead of an item
- add: new operation: Run Game (launches the game with the launch options configured in Steam)
- add: settings to enable/disable the startup update check and to specify the update check repository
# v0.7.3
- change: UI Appearance (use Semi Theme) (thanks @TiO2EvoLve)
- add: new operation: Delete Addons with Missing Files
- add: AppImage support (thanks @ycna07)
- improve: UI of addon move
- improve: the width, height and maximized state of the MainWindow will be saved into the AppSettings
- fix: the VPK conflict check system doesn't take into account reference addons
- fix: the game path validity checker doesn't recognize Left 4 Dead 2 Dedicated Server
- fix: clicking the check button in Problem List will cause the application to crash in some cases (issue #37)
- bugfixes
# v0.7.2
- fix: addon preview image customization doesn't work in some cases
- fix: VPK conflict check will fail if there're invalid VPKs (issue #30)
- add: VPK file validity check
- add: new shortcut keys: F2 to rename addon, Enter to submit editing and Esc to cancel editing (issue #29)
- add: new context menu item: Open Workshop Page (issue #29)
- add: Linux support (issue #27)
- add: process file customization settings
- improve: shorten the pushed link VPK file name to avoid problems caused by long file name (issue #27)
- bugfixes
# v0.7.1
- add: new context menu item: create reference addons based on selected addons
- add: new tool: File Name Fixer (this tool might help you solve the problem of missing addon files)
- add: web proxy credential settings (issue #19)
- improve: import of addons
- improve: addon problem check system
- improve: the backup file won't be created if it's the same as the latest one
- improve: GUI appearance
- bugfixes
# v0.7.0
- add: VPK conflict checking system
- add: new addon type: reference addon (you can use this type to operate the same addon in different groups)
- add: addon dependency management
- add: new tool: Problem List
- add: new tool: Addon Name Auto Setter
- add: new tool: File Cleaner (supports deleting redundant VPK files for workshop items, download temp files and empty directories)
- add: new tool: Workshop VPK Finder
- add: .addonroot file backup function
- add: support import and export for .addonroot files
- add: addon deletion progress window
- add: mechanism of addon linked files: all files with the same name as the addon file will follow the addon when it is moved
- add: alternative method of customizing addon preview image: place an image file with the same name next to the addon file (issue #17)
- add: web proxy address setting (issue #19)
- add: Addon Advanced Panel
- add: singleton mode: only one app instance is allowed to run at the same time
- fix: deletion of addons doesn't delete the corresponding files in some cases
- improve: better download logic of WorkshopVpkAddon
- improve: move the addon priority setting to the AddonNode view and support addon global priority (now AddonGroups have priority too)   
- remove: Flat VPK List (you can enable the Flatten option of the search options to realize this function approximately) 
- add: Path and Parent Group to AddonNodeView
- add: hotkeys "Ctrl+F" to focus the search text box, "Delete" to delete the selected addons and "Enter" to confirm operations in confirmation dialog boxes
- add: app color theme settings (supporting Light and Dark)
- add: addon sort method and addon view kind will be memorized
- add: new addon sort methods: Sort by Tags, Sort by Priority, Sort by Global Priority, Sort by Problem Count
- add: game path auto finding
- change: rename "Default Order" to "No Sort"
- improve: improve the addon problem checking system
- upgrade: .NET from 8.0 to 10.0
- upgrade: upgrade dependent packages
- bugfixes
# v0.6.1
- add: addon preview image customization (issue #11)
- upgrade: update dependent packages
- add: workshop preview image cache (issue #11)
- fix: hotkeys conflict with TextBox (issue #12)
- bugfixes
# v0.6.0
- change: rename L4D2AddonAssistant to FireAxe
- add: addon tag management
- add: add the ability to apply tags from workshop
- add: add some menu items to AddonNodeExplorerView
- fix: push will fail if there're files with the same name
- improve: improve performance
- improve: add version check when opening directory
- improve: auto remove WorkshopVpkFileNotLoadProblem when the download completes
- change: rename the menu item "File->Open" to "File->Open Directory"
- add: add menu item "File->Close Directory"
- bugfixes
# v0.5.1
- fix: too many download tasks will crash the program (issue #7)
- fix: cancelling a workshop collection creation will crash the program
- fix: avoid circular references in linked workshop collections
- add: moving addons display
- add: support Ctrl+X and Ctrl+V to move addons and support mouse side button to goto the parent group
# v0.5.0
- add: workshop collection creation
- add: auto set the name of the workshop addon after download
- add: auto redownload items (disabled by default)
- add: flat vpk list window
- add: open workshop page button
# v0.4.1
- improve: select all text when edit text
- fix: some workshop links can't be parsed
- improve: auto refresh images after downloading
- fix: add try/catch block on opening clipboard
- fix: "Single" strategy of enablement problem
# v0.4.0
- fix: renaming bug
- improve: change the deletion behavior from direct deletion to move to recycle bin (Windows only)
- add: show in the file explorer (Windows only)
- add: auto detect workshop item link in the clipboard
- add: vpk priority setting
# v0.3.0
- add: creation time display
- add: sort by creation time
- add: randomly select
- fix: fix some bugs
- add: download list window
- add: an error dialog box will pop up if the user opens the directory "left4dead2/addons"
# v0.2.0
- improve: AddonNodeView
- fix: WorkshopVpkAddon.FullVpkFilePath is sometimes not updated
- improve: WorkshopVpkAddonSectionView
- improve: check addons after import and check addons before push
- add: check for updates
- add: addon problems display