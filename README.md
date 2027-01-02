# <img src="README_Image/LargeIcon.png" width="60" height="60" alt="icon" align="left" />WindowTabs <br>(Standard-Software edition)

<details>
<summary><b>Language:</b> <a href="README_Japanese.md">Japanese</a>, <b>English</b>, Other</summary>

[Bulgarian](README_Bulgarian.md), [Croatian](README_Croatian.md), [Czech](README_Czech.md), [Danish](README_Danish.md), [Dutch](README_Dutch.md), [Estonian](README_Estonian.md), [Finnish](README_Finnish.md), [French](README_French.md), [German](README_German.md), [Greek](README_Greek.md), [Hungarian](README_Hungarian.md), [Indonesian](README_Indonesian.md), [Italian](README_Italian.md), [Korean](README_Korean.md), [Latvian](README_Latvian.md), [Lithuanian](README_Lithuanian.md), [Norwegian](README_Norwegian.md), [Polish](README_Polish.md), [Portuguese](README_Portuguese.md), [Romanian](README_Romanian.md), [Serbian (Latin)](README_Serbian_Latin.md), [Simplified Chinese](README_Chinese_Simplified.md), [Slovak](README_Slovak.md), [Slovenian](README_Slovenian.md), [Spanish](README_Spanish.md), [Swedish](README_Swedish.md), [Thai](README_Thai.md), [Traditional Chinese](README_Chinese_Traditional.md), [Turkish](README_Turkish.md), [Ukrainian](README_Ukrainian.md), [Vietnamese](README_Vietnamese.md)

</details>

![Tabs](README_Image/Tabs.png)

https://github.com/user-attachments/assets/89d04d51-f0cf-4160-81b2-069f421262a6

WindowTabs brings windows from different apps together in a tabbed interface on Windows.

<details>
<summary>Read more about WindowTabs and the goals behind its development</summary>

### I'd like WindowTabs to greatly enhance how you use Windows

WindowTabs is a tool that greatly enhances Windows productivity.

In an era when smartphones and tablets can handle web browsing and entertainment, using a Windows PC probably means you're doing some kind of creative work: accounting, customer support, presentations, business management, legal paperwork, electronic medical records, video editing, illustration, or software development.

If that describes your daily work and you want Windows to be easier to use, I really hope WindowTabs can help you work more comfortably and efficiently. I've developed its features over many versions with those needs in mind.

### Why a tab UI?

As you can feel from using a browser every day, a tabbed interface is intuitive and comfortable.

WindowTabs brings that same ease of use to windows across your desktop. Once you try it, I think you'll appreciate how much it helps you get work done. Switching between windows takes less effort, leaving you free to focus on the task at hand.

### Microsoft once prototyped a Windows-wide tab UI, but the project was abandoned

Microsoft once aimed to bring tabbed management to all windows through an experimental Windows feature called **Sets**.
It was discontinued. Perhaps integrating it into the OS while preserving backward compatibility proved too difficult, causing errors and bugs, and the benefits were judged too small for the complexity.

Although the project fell through, I think its vision was wonderful.
WindowTabs provides an excellent tabbed interface for almost any window without being built into the OS itself.
Using WindowTabs every day shows me just how comfortable switching and managing windows can be, and how much it helps me work efficiently.

### What's enhanced in the Standard-Software edition

In addition to managing windows with tabs on their top, bottom, left, and right edges, the Standard-Software edition of WindowTabs lets you snap windows to any screen edge or move them to another display in one action. Its snapping features go beyond those built into Windows. There is no need for long-distance dragging and dropping, which is particularly useful with multiple displays.

### About me (satoshi-yamamoto, the author of the Standard-Software edition)

I've been a paid user of WindowTabs since before it was open-sourced, and I've always loved its tabbed interface. Having used many similar tools, I know this way of working thoroughly, and I think I know tabbed interfaces very well.

I've long hoped this way of working would reach more people and help everyone work more efficiently.
So I'm delighted to have the opportunity to improve WindowTabs as open source and share my ideas about how it should work and feel with others.

I keep improving WindowTabs little by little, asking myself: "How can I make working with windows more efficient for more people — in other words, how can I help more people get their work done faster?"

So far, I'm happy to have built and shared something with a wide range of features that work reliably.

### How to use it

Everyone uses Windows differently, so I imagine each person will find their own useful ways to use WindowTabs. Here are some typical examples:

- Operate Chrome, Edge, and Firefox — along with each one's incognito / private windows — all as a single browser window.
- Manage multiple Excel windows, or multiple Word and PowerPoint windows, as a single office app window.

I (satoshi-yamamoto) am a software developer; in my day job I build web applications. I've built things like a browser-based drawing tool, an in-browser car navigation app, and business chat tools.

I group multiple VSCode, Visual Studio, Terminal, WinMerge, file explorer, image viewer, Excel, and browser windows with WindowTabs, snapping them to the left and right of each display. Even apps with their own tabs can be managed at the window level, creating multiple levels of tab organization. This lets me manage a great many windows with little effort.

### I'd be truly happy if you'd recommend it to people around you

If you know someone who works by switching between lots of windows, I'd be delighted if you'd suggest, "Why not give WindowTabs a try?" Some of its convenience only becomes clear when you use it yourself.

I'm building this primarily because I want it for myself. But if it can be useful to others and bring even a small positive impact to their work, that would make me very happy as a software developer. My thanks go to all of you who use it.

If you have any feedback, I'd love to hear it on GitHub Issues.

</details>

## Download

Supported: Windows 10 / Windows 11  
Latest version: ss_2026.12.28 · [Release notes version.md](version.md)

<a href="https://github.com/standard-software/WindowTabs/releases">![GitHub Downloads (all assets, all releases)](https://img.shields.io/endpoint?url=https%3A%2F%2Fraw.githubusercontent.com%2Fstandard-software%2FWindowTabs%2Fbadge-data%2Fdownloads.json)</a>

[Download a release](https://github.com/standard-software/WindowTabs/releases)

- **WtSetup.msi**: follow the installer (default: `Program Files\WindowTabs`).
- **WindowTabs.zip**: extract and run `WindowTabs.exe`. For settings you can carry with you, see [Settings files and portable use](#settings-files-and-portable-use).

## Getting started

Right-click the tray icon → Settings → Programs to choose which apps get tabs. Right-click a tab for its commands.

Auto Grouping brings windows of the same app together; shared categories (1–10) group different apps. Enabling either also groups open windows; tabs you detach afterwards stay separate.

## WindowTabs features

### Select and move several tabs

![Two selected tabs](README_Image/ShotMultiSelect.png)

- Ctrl-click to select or deselect; Shift-click to select a range.
- Menu commands also apply to the selected tabs.
- Reorder several selected tabs at once.
- Detach or join several selected tabs at once.
- Change the left/right or top/bottom alignment of selected tabs, or move them to another edge.
- With several tabs selected, the add-tab button [+] launches the program of each selected tab.

### Snap windows into position

| Choose from the menu | Result |
| --- | --- |
| ![Snap size and position menu](README_Image/ShotSnapMenu.png) | <img src="README_Image/ShotSnapResult.png" width="564" alt="Window snapped to the left half"> |

- Snap like Windows' own snapping, with finer control.
- Snap to an edge while keeping the window size, or snap to a percentage of the display.
- Move windows to any edge or corner.
- Resize windows to a chosen size.
- Snap a tab group to the left, right, top or bottom of the display with the Snap Left / Snap Right / Snap Top / Snap Bottom shortcut keys (Ctrl+Shift+Win+← / → / ↑ / ↓ by default).
  - Press again to move to the next display; from the last display it wraps around to the other end.
  - A width or height that nearly fills the display (over 95%) is halved.
- Snap maximize and Move top left / Move top right / Move bottom left / Move bottom right shortcut keys can also be set (none by default).
- Tool buttons do the same: besides the left and right snap buttons there are up and down snap, corner move and snap maximize buttons (hidden by default).

### Snap panel

| One display, Standard | Two displays, 70% |
| --- | --- |
| <img src="README_Image/SnapPanelOneDisplay.png" width="361" alt="Snap panel for one display: Standard, left half"> | <img src="README_Image/SnapPanelTwoDisplays.png" width="428" alt="Snap panel for two displays: 70%, right side of the second display"> |

- Pick a destination on a map of your displays to place the tab group.
- Switch between Move, Standard, 90%, 70%, 50% and 30%.
- Hover to light up the destination, click to move. Press Esc or Cancel to close.
- Open it from "Snap panel..." in the group menu or from its tool button.

### Move to a chosen tab group

![Join another tab group](README_Image/MoveTabGroupToGroup.png)

- Join a tab group to another tab group you choose.
- Detach selected tabs and choose where to place them, or join them to another tab group you choose.

### Tabs on four edges in one tab group

![Tabs on four edges](README_Image/ShotDirectionBefore.png)

- Align tabs left or right on the top and bottom edges, and top or bottom on the left and right edges.

### Tell tabs apart with pins and colors

![Pinned tabs showing only icons](README_Image/PinnedTabIcon.png)
![Pinned tabs with icons and pin buttons](README_Image/PinnedTabWidth.png)

- Pin tabs; pinned tabs line up at the left end on the top and bottom edges, and at the top end on the left and right edges.

<img src="README_Image/PinnedColorTab.png" width="558" alt="Tab color menu">

- Give tabs a color, and choose whether to draw it as a background, underline, or border.

### Add-tab button

![Right-click menu of the add-tab button](README_Image/ShotAddTabMenu.png)

- Show an add-tab button [+] after the last tab on each edge.
- Left-click: launch the same program as the active tab and add it as a tab.
- Right-click: choose the program to launch from a list.
- Show or hide the button for each edge.

### Tool buttons

![All tool buttons shown](README_Image/ToolButtons.png)

- The tool buttons can all be shown at once, as above: group menu, settings, snap left/right/up/down, the four corner moves and snap maximize, plus close-all at the end. Choose which to show in Settings > Tabs > Tool buttons and tab bar.

![Right-click menu of the close-all-tabs button](README_Image/ShotCloseAllMenu.png)

- Show a close-all-tabs button [x] after the last tab.
- Left-click: close all tabs after a confirmation in a panel that opens from the button. With several tabs selected, only the selected tabs are checked in the panel. Other windows stay usable while the panel is open, and pressing the button again closes it.
- Right-click: close all tabs, the selected tabs, or the unselected tabs, for the whole group or for one edge, without a confirmation.

![Menu of the group menu button](README_Image/ShotGroupMenu.png)

- Show a group menu button [≡] before the first tab.
- Click: open a menu for the whole group, such as moving the tab group, joining it with another group, and its behavior settings.
- "Tab Direction (all tabs)" below the behavior menu moves all tabs to the top, left, right or bottom. It is hidden when only one edge is enabled.

- Settings button: open the settings.
- Left and right snap buttons: snap the tab group to the left or right of the display. After a press, the mouse cursor follows the button (can be turned off in the settings). A right-click opens the position move menu.
- Up and down snap buttons, corner move buttons and a snap maximize button work the same way (hidden by default).

- These are tool buttons, shown together on one edge of the group.
- Selecting top, left, right or bottom as the display position shows them on that edge even when it has no tabs.

### More tab commands

- Every feature you would expect from a tab UI is there.
- Drag a tab to the middle of a window to detach it from its tab group; drag it near an edge to join it to that edge.
- Rename a tab by right-clicking it.
- Add a tab by launching another instance of the app in the selected tab. You can also choose its position or tab group.
- Close the tabs to the right or left of a tab, all tabs on an edge, or the whole group.
- Rest the pointer on a tab to see a preview of its window. The wait time and the size can be changed in the settings.

### Compatibility

- Full support for multiple displays with different scaling levels.
- Full support for virtual desktops.
- Supports UWP apps, treating them together as one executable for tabs and auto grouping.

### Tray menu and languages

![Tray menu](README_Image/TaskTrayMenuImage.png)

- Use the tray menu to change language, temporarily disable tabs, or check for updates. Language changes need no restart.
- While running, WindowTabs checks for a new version about once every 10 hours and notifies you when one is available (turn it off with [Automatically check for updates] on the [General] settings page). Updating launches the MSI installer, or replaces the ZIP executable and restarts it.
- Supported languages
  - English, Japanese (including Kansai and Tohoku dialect files), Chinese (Simplified and Traditional), Korean, French, German, Italian, Spanish, Portuguese, Turkish, Polish, Vietnamese, Indonesian, Dutch, Swedish, Danish, Norwegian, Finnish, Czech, Slovak, Hungarian, Romanian, Greek, Bulgarian, Croatian, Serbian (Latin), Slovenian, Ukrainian, Estonian, Latvian, Lithuanian, and Thai.

## WindowTabs settings

### Programs

![Programs](README_Image/SettingsPrograms.png)

- Choose which programs get tabs. (When tabs are on for all programs by default, you choose which programs to exclude.)
- Store apps (Sticky Notes, Calculator, and so on) can also be chosen one by one.
- Remove settings that are no longer used.
- Turn on auto grouping. Programs given the same category are joined together automatically.

### Tabs on four edges

![Tabs settings](README_Image/SettingsAppearance.png)

![Tab shape options](README_Image/SettingsAppearanceTabShape.png)

- Set styles, sizes, and alignment separately for each edge.
- Side tabs support vertical or horizontal text, and changes apply without restarting.

### Tool buttons and tab buttons

![Tool buttons and tab bar settings](README_Image/SettingsToolButtons.png)

![Tab buttons settings](README_Image/SettingsButtons.png)

- Choose the edge for the tool buttons (the group menu button [≡], the settings button, the snap and move buttons, and the close-all-tabs button [x]) and which of them to show, from a checked list.
- Choose what a click on the close-all-tabs button does, and how the close button on tabs and the pin button on pinned tabs are shown.

### Dark mode and color themes

![Color settings](README_Image/SettingsColor.png)

![Light tab color themes](README_Image/SettingsColorThemeListLight.png)

![Dark tab color themes](README_Image/SettingsColorThemeListDark.png)

- Choose a tab color theme from a list that previews its tabs.
- There are 17 light and 22 dark built-in themes; the Actions menu can pick one at random.
- The add-tab button and the close-all-tabs button have their own colors.
- Edit and save themes, and share them through the clipboard.
- You can also submit themes through [WindowTabs GitHub Issues](https://github.com/standard-software/WindowTabs/issues).

### Snapping and mouse actions

![Interaction settings](README_Image/SettingsInteraction.png)

### Startup, tab visibility, and general settings

![General settings](README_Image/SettingsGeneral.png)

### Keyboard shortcuts

![Shortcut key settings](README_Image/SettingsShortcutKeys.png)

- Keyboard shortcuts are active only while working in a target window.

## Settings files and portable use

![System settings](README_Image/SettingsSystem.png)

- Settings are saved in `%APPDATA%\WindowTabs\WindowTabsSettings.json`.
- If that file is absent, WindowTabs uses `WindowTabsSettings.json` beside the exe.
- You can use this to create a portable version.
- The System tab shows the active file and lets you copy or move it to the exe folder, or return it to APPDATA.

<details>
<summary>Backups, overrides, and migration</summary>

- The latest 10 backups are kept in `%APPDATA%\WindowTabs\`, including backups of portable settings.
- Bundled `Settings\` files are overwritten on updates. Place same-named files in `%APPDATA%\WindowTabs\Settings\` for per-key overrides.
- `VersionFolder.json`: for listed executables, ignores path folders containing only digits and dots so updates retain app settings. Store apps are handled automatically.
- `FramelessWindow.json`: include apps with custom frames using `"example.exe": true`. Specify invisible margins as `"example.exe": { "left": 26, "top": 23, "right": 26, "bottom": 29 }` (pixels at 100% scaling).
- Override translations by putting only changed keys in same-named files under `Settings\Language\`. To add a language, provide its file and `FileList.json`. `FileList.json` replaces the entire language list.
- Old `WindowTabsSettings.txt` files are copied to JSON on first launch. The old file remains but receives no later changes. Move edits from the old `Language\` folder to the user override folder above.
- Old `Window_Margin.json` / `WindowMargin.json` files are no longer needed. MSI removes old files beside the exe; ZIP leaves them. Files in APPDATA remain. Leftover files are harmless.

</details>

## Saving and restoring

Tab groups are saved every 10 seconds and restored after WindowTabs or Windows restarts. Workspaces let you save and recall layouts, decorations, pins, names, and alignment.

![Workspace settings](README_Image/SettingsWorkspace.png)

<details>
<summary>Restore behavior and virtual desktops</summary>

- Reopened windows are matched by app and title. If a title is not yet final, restoration waits for it. Records are kept for 30 days for unopened windows and 8 days for manually closed tabs.
- A group spans virtual desktops. Tabs on another desktop are dimmed; clicking one switches desktops. Groups with no windows on the current desktop are hidden.
- New workspaces can save tabs on the current desktop or all desktops. Restoring does not move windows between desktops. Joining groups does not switch desktops either.
- If WindowTabs becomes unresponsive, Watchdog restarts it and restores tab groups.

</details>

## Tab Context Menu

<details>
<summary>Details</summary>

```
Target tab : (tab name) : (N)-tab group — a display-only caption showing which tab the menu acts on and the size of its tab group (not selectable)
---
New tab : execute (exe name)
  Right of this tab
  Right end of tabs
  ---
  Position (same submenu as "Position Move")
  ---
  Link to another tab group
Close Tab
  Close this tab
  ---
  Close {N} tabs to the left
  Close {N} tabs to the right
  ---
  Close all top tabs except this one ({N})
  Close all top tabs ({N}) (uses the clicked tab’s edge)
  Close all tabs ({N})
---
Snap panel...
Position Move
  Snap Left / Snap Right / Snap Top / Snap Bottom / Snap Maximize
  ---
  Snap 90% / 70% / 50% / 30% (each)
    Left / Right / Top / Bottom
    Top Left / Top Right / Bottom Left / Bottom Right
    Center / Center Horizontally / Center Vertically
  ---
  Snap Desktop (multi-monitor only)
  ---
  Move
    Left Edge / Right Edge / Top Edge / Bottom Edge
    Top Left / Top Right / Bottom Left / Bottom Right
    ---
    Center (keeps the size, also to another display)
  Size (pick from a list; not in the submenus for detaching or new tabs)
---
Link this group to another tab group (submenu lists the tab groups to link to)
Link tabs from another group to this group (submenu lists the source tab groups and their tabs)
---
Detach this tab
  Position (same submenu as "Position Move")
  ---
  Link to another tab group
---
Tab Group Behavior (settings for this tab group only)
  Tool button position
    Hidden / Show on the first edge with tabs / Show on top tabs / Show on left tabs / Show on right tabs / Show on bottom tabs
  Show tab bar
  ---
  Prevent moving windows and resizing them from the top
  Leave room for tabs when snapping
---
Tab Alignment
  Align this tab to Left
  Align this tab to Right
  ---
  Align all top tabs to the left
  Align all top tabs to the right
Tab Direction
  Change the direction of this tab (or Change the direction of {N} selected tabs)
    Top tabs / Left tabs / Right tabs / Bottom tabs
  Change the direction of all top tabs (uses the clicked tab’s edge)
    Top tabs / Left tabs / Right tabs / Bottom tabs
  Change the direction of all tabs
    Top tabs / Left tabs / Right tabs / Bottom tabs
Tab Pin
  Pin this tab
  Unpin this tab
  ---
  Pin all top tabs (uses the clicked tab’s edge)
  Unpin all top tabs
  ---
  Pin all tabs
  Unpin all tabs
Tab Color Settings
  This tab color
    Red / Blue / Green / Yellow / Purple / Orange / Pink
    ---
    (same 7 colors, Underline variants)
    ---
    (same 7 colors, Border variants)
  Clear this tab color
  ---
  Clear color settings on all tabs
Tab Name
  Rename this tab : (tab name)
  Reset this tab name : (name after reset)
---
System
  Copy (exe name) path
  Copy window title : (window title)
  ---
  Open folder of (exe name)
  Force kill this process
Settings...
```

In multi-select, per-tab items show "Selected {N} tabs...". When the tab you right-clicked is not in the selection, they read "Selected {N} tabs + target tab...".

</details>

## Acknowledgments

This Standard-Software edition is forked from payaneco's repository and incorporates some code implementations from leafOfTree's version. Maintained by [Satoshi Yamamoto (@standard-software)](https://github.com/standard-software).

<details>
<summary>Read more about the project history and the lineage of forks</summary>

WindowTabs was originally developed by Maurice Flanagan in 2009 and was offered as both free and paid editions at the time. The original author has since open-sourced it.

- https://github.com/mauricef/WindowTabs (404 Not Found)

Mr./Ms. redgis forked it and migrated to VS2017 / .NET 4.0.

- https://github.com/redgis/WindowTabs

Mr./Ms. medlir hosts the source code.
- https://github.com/medlir/WindowTabs

Looking at the commit log, Mossy Flanagan made the early commits.
- https://github.com/mossy-xyz

Mr./Ms. payaneco forked medlir/WindowTabs's source code.
- https://github.com/payaneco/WindowTabs
- https://github.com/payaneco/WindowTabs/network/members
- https://ja.stackoverflow.com/a/53822

Mr./Ms. leafOfTree also created a fork with various improvements:
- https://github.com/leafOfTree/WindowTabs
- https://github.com/leafOfTree/WindowTabs/network/members

</details>

## Building from Source

<details>
<summary>Details</summary>

### Prerequisites

- Visual Studio 2026 Community Edition
- WiX Toolset v3.11 or newer (for building the MSI installer)

### Build Scripts

**build_release.bat** in the project root builds both the MSI installer and the portable ZIP distribution.

- Output: `exe\installer\WtSetup.msi`, `exe\zip\WindowTabs.zip`

</details>

## Links

<details>
<summary>Details</summary>

### English Resources

- WindowTabs - Download  
  https://www.softpedia.com/get/Desktop-Enhancements/ssWindowTabs.shtml

- WindowTabs - OpenSource-DVD.org  
  https://www.opensource-dvd.org/software/windowtabs.html

### Japanese Resources

- WindowTabs のダウンロード・使い方 - フリーソフト100  
  https://freesoft-100.com/review/windowtabs.html

- どんなウィンドウもタブにまとめられる「WindowTabs」に日本語派生プロジェクトが誕生（窓の杜） - Yahoo!ニュース  
  https://news.yahoo.co.jp/articles/523e4c5b9db424bb1edfc582d647c1624a9b7502 (404 Not Found)

- どんなウィンドウもタブにまとめられる「WindowTabs」に日本語派生プロジェクトが誕生 - 窓の杜  
  https://forest.watch.impress.co.jp/docs/news/2067165.html

- WindowTabs のダウンロードと使い方 - ｋ本的に無料ソフト・フリーソフト  
  https://www.gigafree.net/utility/window/WindowTabs.html

- C# - WindowTabs というオープンソースを改良してみたいのですがビルドができません。何か必要なものがありますか？ - スタック・オーバーフロー  
  https://ja.stackoverflow.com/questions/53770/windowtabs-というオープンソースを改良してみたいのですがビルドができません-何か必要なものがありますか

- 全Windowタブ化。Setsで頓挫した夢の操作性をオープンソースのWindowTabsで再現する。 #Windows - Qiita  
  https://qiita.com/standard-software/items/dd25270fa3895365fced

</details>

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [standard-software](https://github.com/standard-software)
- Approvers: [standard-software](https://github.com/standard-software)

Releases up to ss_2026.11.11 are not signed.

### Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.

## License

This project is open source and licensed under the MIT License.

## Comments

If you have any issues, please contact us via GitHub Issues or email: `standard.software.net@gmail.com`

Issues are the quicker way to reach me.
