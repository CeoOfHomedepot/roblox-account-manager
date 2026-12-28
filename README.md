# Flam's Account Manager

A Windows app for people who play several Roblox accounts. Your accounts sit in one list, and you can launch one or many of them into a game from there.

[![Download Flam's Account Manager](https://img.shields.io/badge/Download-Flam's%20Account%20Manager-2ea44f?style=for-the-badge)](https://github.com/CeoOfHomedepot/roblox-account-manager/releases/latest/download/Roblox.Account.Manager.exe)

[![Latest version](https://img.shields.io/github/v/release/CeoOfHomedepot/roblox-account-manager)](https://github.com/CeoOfHomedepot/roblox-account-manager/releases/latest)
[![Downloads of the latest version](https://img.shields.io/github/downloads/CeoOfHomedepot/roblox-account-manager/latest/total)](https://github.com/CeoOfHomedepot/roblox-account-manager/releases)

![Accounts page: the list of accounts, with the launch panel beside it](Images/accounts.png)

## Contents

- [Start in three steps](#start-in-three-steps)
- [Is it safe?](#is-it-safe)
- [Keep these private](#keep-these-private)
- [What you can do](#what-you-can-do)
- [Questions and answers](#questions-and-answers)
- [Download, update and remove](#download-update-and-remove)
- [For maintainers](#for-maintainers)
- [License and credits](#license-and-credits)

## Start in three steps

1. **[Download the app](https://github.com/CeoOfHomedepot/roblox-account-manager/releases/latest/download/Roblox.Account.Manager.exe)** and open it. It installs itself and adds shortcuts. If Windows asks for the .NET 10 Desktop Runtime, let it install that.
2. Press **Add account** and sign in to Roblox as usual. Do this once for each account.
3. Select the accounts you want, paste a game link into the **Game** box and press **Join**.

The app shows you these steps the first time you open it. That is all you need to play. The rest of this page is for when you want more.

## Is it safe?

You are trusting this app with your Roblox accounts, so here is what it does with them, and how to check.

- **Your accounts stay on your PC.** They are in `AccountData.json`, in the app's own folder. Windows encrypts the file (with a feature called DPAPI) so that only your Windows user on this PC can open it. You can add an [app password](#set-an-app-password) on top of that.
- **Nobody collects them.** The app sends your cookies and passwords to Roblox and to nobody else. The one exception is yours to make: the [local web server](#for-people-who-write-scripts) can give cookies to your own programs, if you turn on that permission. There are no ads, and nothing follows what you do. The app does count how many people use it, without knowing who: see [What it connects to](#is-it-safe).
- **You can keep passwords out of it.** The app saves the password you sign in with only if **Save passwords** under **Settings > General** is on. It is off for new users; if you used the app before, your choice stays as it was. The accounts stay signed in either way.
- **The code is public, except for one part.** Anyone can read what the app does. Only the code that signs members in for [early access](#download-update-and-remove) is kept private; it does nothing unless you turn early access on. You may read it, but not copy it or build your own version: see [License and credits](#license-and-credits).
- **Updates are checked.** The app only installs an update that carries this project's signature.

**What it connects to**

| Where | Why |
|---|---|
| Roblox | Signing in, launching, and everything about your accounts and games |
| GitHub | Looking for updates and downloading them |
| ipwho.is | Finding a game server's region, when you look one up. It gets the server's address, not your account |
| Discord | Only if you set up alerts, and only to your own webhook |
| Our server (flams-cloud.workers.dev) | Counting how many people use the app. Every 10 to 14 minutes it gets a random number and the app's version, nothing about you or your accounts. Like any website, it sees the internet address the request comes from. Turn it off with **Settings > General > Count me in the number of people using the app**. If you turn on early access, it also checks your membership, and signing in sends another random number that stands for your PC. And, only if you turn on the **This PC stops responding** alert, telling you when this PC is gone: for that it keeps your webhook's address and this PC's name, and turning the alert off erases both |

Sign-in windows use Microsoft Edge WebView2, which may contact Microsoft by itself. Phone control, the web server and Account Control accept connections from other devices or programs, but only once you turn them on.

**What it can't protect you from**

- A harmful program running under your Windows user could open your accounts too, so be careful what else you run. An app password stops it from opening the account file, but not from reaching an app that is open and unlocked, or from changing the app or its settings and waiting for you to unlock it.
- An account export is not encrypted. Delete it when you are done with it.
- Roblox could act against accounts for how they are used. See [Will I get banned?](#can-i-really-play-several-accounts-at-once-will-i-get-banned)
- No outside company has audited the app.

### Set an app password

This is optional. Under **Settings > General > Accounts**, choose **Set...** next to **App password**. The app then asks for it each time it starts, and the account file and its backup can't be opened without it. You can change or remove it in the same place.

- **It can't be reset.** If you forget it, your accounts can only come back from a backup, which has its own password, or by signing in again. Make a backup first.
- **It protects this app's files, not other copies.** Exported accounts, the files of another account manager you moved from, older versions of the account file that Windows or a cloud drive kept, and the sign-in that Roblox itself saves on your PC all open without it. If you think somebody already has your cookies, sign out of all sessions on Roblox: a new app password does not help against that.
- **Older versions can't open a locked file.** Remove the password before you go back to one.
- Scheduled launches, alerts and phone control wait until you have entered it.

### Report a security problem

Please do not post it in public. [SECURITY.md](SECURITY.md) says how to report it privately.

### Check that your download is real

Only download from this repository's [Releases](https://github.com/CeoOfHomedepot/roblox-account-manager/releases) page. From version 4.4.1 on, GitHub also keeps a signed record of each release, called an attestation. It proves that the exe was built by GitHub from the code here plus the private early access part, and was not swapped or changed afterwards. Which private part went in is noted in `tools/private-part.txt`.

To check yours, install the [GitHub CLI](https://cli.github.com), sign in with `gh auth login`, and run this in the folder with your download:

```powershell
gh attestation verify Roblox.Account.Manager.exe --repo CeoOfHomedepot/roblox-account-manager
```

It says that verification succeeded if the file is real. If it finds no matching attestation for version 4.4.1 or newer, do not open the file.

## Keep these private

> [!WARNING]
> Never send these to anyone, whatever reason they give:
>
> - **A cookie** (`.ROBLOSECURITY`). Whoever has it can use the account without the password.
> - **Your `AccountData.json`**, an account export, or a backup together with its password.
> - **A launch ticket, or a launch link with a ticket in it.** It signs somebody in as you.
>
> Do not paste JavaScript into a signed-in browser window, or enter a Quick Log In code, unless you know exactly where it came from.

## What you can do

### Look after your accounts

- **Add accounts** by signing in, or in bulk from a list of `user:pass` lines, from cookies, or from an earlier export. The small arrow beside **Add account** has these choices.
- **Give each one an alias and a description**, and sort accounts into groups. You can drag accounts into a group and click a group's name to collapse it. Right-click the name to rename the group.
- **Make your own tabs** with the **+** above the list, up to 10. Right-click accounts or a group and choose **Move to Tab**. Drag tabs to reorder them, right-click one to rename it, and fold them away with the arrow.
- **See them as cards or as a table**, and search with Ctrl+F. Ctrl+K searches everything: accounts, presets, games, pages and settings.
- **Hide accounts or whole groups** when you share your screen. Right-click and choose **Hide**; they move to the **Hidden** tab. The Performance page still lists them. **Hide usernames** covers the names in the list.
- **Check that accounts still work.** Right-click and choose **Check Health / Sign In**. The app tests the sign-in, looks for a ban or warning, and can test joining a game without opening Roblox.
- **Stay signed in.** The app asks Roblox for a fresh sign-in every few days.
- **Change account settings on Roblox**: password, email, display name, who can join you, friends and blocks. Right-click and choose **Account Utilities**.
- **See playtime** for today, the last 7 days and in total. It counts games launched from the app and stays on your PC and in your backups.

If you remove an account by mistake, **Undo** is there for about ten seconds.

### Join and launch games

- **Several accounts at once.** Select them and press **Launch**. They start one after another. With **Keep accounts in the same server** ticked, the app picks one public server with room for all of them.
- **Paste almost any Roblox link**: a game, a server, a private server, a share link or a profile. **Paste link** works out what it is.
- **Join a friend** from a list of who is online, or follow a user into their game.
- **Favorites** keep games you play often. One click launches the selected accounts into one.
- **Presets** keep a set of accounts with a game and server. Right-click a preset and choose **Schedule** to launch it at a set time, and close it again later if you like. The app must be open and the PC awake.
- **Large groups** can start in batches with a pause between them, so your PC can keep up.
- **Arrange the windows** in a grid, fit them all on one screen, or put each back where it was, and show each account's name in its window title.

Batches, launch delays and window options are under **Settings > Launching**.

### Find a server or a game

![Servers page: a game's servers with their players, ping and region](Images/servers.png)

The **Servers** page has five tabs:

| Tab | What it is for |
|---|---|
| Servers | Lists a game's servers with players and ping. Right-click one to join it or to look up its region |
| Games | Searches Roblox games by name, or shows the most played ones |
| Favorites | Your saved games and private servers |
| Universe | Shows every place that belongs to a game |
| Outfits | Shows a user's saved outfits, and puts one on your account if it owns the items |

**Find player** on the Servers tab looks for somebody in a game's public servers by comparing avatar pictures. It can miss people.

### Keep accounts in the game

- **Rejoin after a crash.** Right-click an account, then **Rejoin if Roblox Crashes**. It goes back to the same server, or to another one of that game. It tries at most three times in 15 minutes, and never after you close Roblox yourself. The account must have been launched from the app.
- **Anti-AFK** stops Roblox from disconnecting accounts that sit idle for 20 minutes. It is off until you turn it on under **Settings > Launching**. To do its work it briefly focuses each Roblox window and presses a key, and it waits until you leave the keyboard and mouse alone for a moment.
- **The Roblox Watcher** can close clients that lost their connection, fell back to the home screen or look frozen, and can rejoin after a lost connection. It is off until you turn it on under **Settings > Watcher**.
- **Keep the PC awake** while an account is in a game, also under **Settings > General**.

### Make it run smoother

![Performance page: each account's preset, status, processor and memory use](Images/performance.png)

**Performance Mode** limits what each Roblox may use, so background accounts leave more of the PC for the one you play. Pick a preset in the **Performance** card on the Accounts page:

| Preset | For |
|---|---|
| Main | The account you play on. It gets high priority and its own share of the processor. Only one account can have it |
| Balanced | Normal play, with a 60 FPS cap |
| Background | Accounts you leave running: 10 FPS, lowest graphics, muted and minimized |
| Default | The shared limits you set yourself with **Default settings** |
| Custom | Limits for one account, set by hand |

The **Performance** page shows each account's processor and memory use. It also has two more tabs:

- **PC check** estimates how many accounts your PC can run. It also looks for Windows settings that slow it down. It can fix some of them, with an **Undo**, and explains the others.
- **Tuning and savings** can hold background accounts back when the PC is full, and measures what Performance Mode saves you.

FPS caps and graphics changes need Roblox to restart, because Roblox only reads them while it starts. They stay on while you use the window too, unlike the other limits. If you close the app while such accounts are still open, Roblox can keep their cap and graphics for its next start, until you open the app again. The **Live FPS limit** works on a running game, but it works by pausing Roblox from outside many times a second. That is not an official Roblox feature. A game may disconnect or crash, and action against the account can't be ruled out.

### Use your phone and get alerts

- **Phone control** turns your phone into a remote. See who is in a game, launch presets or accounts, close games and press the panic stop. You pair a phone by scanning a code, and the phone never gets cookies or passwords.
  - It works on your home Wi-Fi. To use it from elsewhere you need the free Tailscale app on the PC and the phone.
  - It needs Windows 11.
- **Discord alerts** send a message to your own channel when an account crashes, is disconnected, is signed out, or is closed by the app. You supply the webhook. The disconnect alert needs the Watcher to be on.
- **Hotkeys** work in any program, with keys you choose. One of them is the **panic stop**: it closes every Roblox at once and stops launches and scripts.
- **Windows notifications** tell you about launches, rejoins and updates while you are not looking at the app.

The first three are under **Settings > Hotkeys, alerts & phone**. Notifications are under **Settings > General**.

### Change the look

![Dashboard: a board of widgets such as a clock, account totals and quick launch](Images/dashboard.png)

**Themes** are under **Settings > Appearance**. Nine are built in: Default, Midnight, Crimson, Ocean, Sunset, Neon, Terminal, Sakura and Paper.

- **Customize** opens an editor beside the app, so you see each change as you make it. You can set light or dark, colours, fonts, size and roundness, and a colour, gradient, picture or GIF behind most parts.
- Changing a built-in theme makes your own copy. The original stays as it was.
- **Export** saves a theme with its pictures as one `.ramtheme` file to share. **Import** adds one.
- If text is hard to read over a picture, lower the picture's strength or give the page area a colour.
- GIFs move only while the app is the window in use, unless you change **Play GIFs**.

**Widgets** live on the **Dashboard** page: Clock, Accounts, Roblox clients, System, Quick launch, Recent games, Notes and Picture. Press **Customize** to add, move, resize or remove them, or to send one to the sidebar so it shows on every page.

### Back up, or move to another PC

`AccountData.json` only opens for the Windows user who made it, so copying it to another PC does not work. Use a backup instead:

1. On the old PC, open **Settings > General > Backup** and choose **Back up**. Pick a password of at least 8 characters. Without it nobody can open the file, not even you.
2. Copy the `.fambackup` file to the new PC.
3. Install the app there and choose **Restore** in the same place.

Restoring adds missing accounts and never replaces one that is signed in. It can bring back your settings, themes and scripts too. Roblox renews sign-ins now and then, so accounts from an old backup may need to sign in again.

**Automatic backups** can run daily or weekly, and the newest seven are kept. Another drive is the safest place for them.

### For people who write scripts

You do not need any of this to play. On a new install it is hidden until you turn it on under **Settings > General > Advanced**.

- **Account Control** connects accounts that run its script, `Hive.lua`, in their games. They can send messages, share work, show figures and controls in the app, and be launched again when they stop answering. Several PCs can work as one team. See the [Account Control scripting guide](RBX%20Alt%20Manager/Hive/HiveDocs.md).
- **Scripts in the app** use Lua to launch, close and message your accounts. They cannot read your files, cookies or passwords. The same guide covers them.
- **The local web server** lets other programs on your PC list, launch and change accounts. It is off by default and needs a password. See the [web server API](WEB-SERVER-API.md).

The app does not come with a tool to run scripts inside Roblox. Using one can get your accounts banned.

## Questions and answers

### Why does my antivirus or Windows complain?

The app does things that harmful programs also do. It keeps sign-ins, starts and closes other programs, presses keys for Anti-AFK and replaces its own file to update. The file also has no paid publisher certificate, so Windows may call the publisher unknown.

A warning can be a false alarm, but do not simply ignore it. Make sure your copy is real: see [Check that your download is real](#check-that-your-download-is-real).

### Why is the app in Task Manager twice?

While Performance Mode limits a game, a small second copy of the app runs without a window. If the app is force-closed, it takes the limits off your games and then ends. It connects to nothing.

### Can I really play several accounts at once? Will I get banned?

The app can keep several Roblox windows open, and this is on from the start. If only one opens, close every Roblox, including one next to the clock, and launch again.

Nobody can promise that you will not be banned. This app is not made or approved by Roblox, and Roblox can change its rules or how it works at any time. Many games have rules of their own about alternate accounts. Read them, and do not use accounts you can't afford to lose.

### How do I join a private server?

Paste its link into the **Game** or **Job ID** box, or press **Paste link**, then press **Join**. The account must be allowed into that server. You can save the game as a favorite, and the private server is saved with it.

### What do the coloured dots mean?

| Dot | Meaning |
|---|---|
| Blue | Online |
| Green | In a game |
| Purple | In Roblox Studio |
| Yellow, turning red | Not used for more than 20 days. Its sign-in can expire if you leave it |

Choose which of them you see under **Settings > General > Status dots**.

### The app says my account file could not be loaded. What now?

Do not delete anything. The file may be damaged, or another Windows user may have saved it. The app keeps a copy ending in `.bak` and saves nothing over the original until your accounts load.

1. If the app offers to load its backup file, say yes.
2. If that does not help, restore a `.fambackup` under **Settings > General > Backup**.
3. With no backup, add the accounts again by signing in.

### Does it work on a Mac, Linux or a phone?

No. It needs 64-bit Windows 10 or 11. A phone can only be a remote for the app on your PC.

### How do I report a bug?

Open an [issue on GitHub](https://github.com/CeoOfHomedepot/roblox-account-manager/issues). Say what you did, what you expected and what happened. Add your version, which is under **Settings > General > Updates**.

The **Logs** page often shows the reason. Read what you copy from it first, and take out usernames you want to keep private. Never post cookies, passwords or your account file.

## Download, update and remove

**Download.** Get [Roblox.Account.Manager.exe](https://github.com/CeoOfHomedepot/roblox-account-manager/releases/latest/download/Roblox.Account.Manager.exe), which is always the latest version. When you open it, it copies itself to `%LOCALAPPDATA%\Programs\Roblox Account Manager` and adds Start Menu and Desktop shortcuts. It needs no administrator rights. A copy that has your accounts beside it, or that is alone in its own folder, stays where it is. Older versions are on the [Releases](https://github.com/CeoOfHomedepot/roblox-account-manager/releases) page.

**If it does not start**, install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). Sign-in windows use Microsoft Edge WebView2, which most PCs already have. The app offers its download page if it is missing.

**Update.** New versions download in the background and install when you exit the app, or at once with **Restart now**. The app checks each download before it installs it, and leaves your accounts and settings alone. **Update log** in the sidebar shows what changed. You can turn automatic updates off, or check by hand, under **Settings > General > Updates**.

**Early access.** Members with the Early Access role on the Discord server can get the next version before everyone else. Turn on **Get updates early** under **Settings > General > Early access** and sign in with Discord. One Discord account works in one copy of the app at a time; to recognise your PC when you sign in again, the app sends a random number it made up for this. It sends nothing about your Roblox accounts. When the membership ends, the app goes back to the released version by itself.

**Remove.** Close the app, then use **Settings > Apps > Installed apps** in Windows. Your accounts and settings stay in the app's folder in case you come back. To erase them too, delete that folder.

## For maintainers

The [license](LICENSE) does not allow others to build the app. To build it, you need Windows and the .NET SDK version named in [`global.json`](global.json). Early access is missing from such a build, because its code is not public. Then run:

```powershell
dotnet publish "RBX Alt Manager/RBX Alt Manager.csproj" -c Release -o publish
```

The exe is in the `publish` folder. A build you make yourself can check for updates but never replaces itself.

### Releases

- A push to `master` runs [`release.yml`](.github/workflows/release.yml), which builds, signs, attests and publishes a release. A push that only changes documentation does not. Put `[skip ci]` in the commit message to skip one on purpose.
- The version's first two numbers are `<VersionPrefix>` in the project file. The third counts up by itself.
- [`release_notes.py`](tools/release_notes.py) writes the update log from commits. Start the title with the feature (`PC check: one-click fixes`). In the body, use `+` for added, `~` for changed and `-` for removed lines. `Update log: none` leaves a commit out.
- The app reads releases without signing in, so the repository must stay public. If it is renamed or forked, change `Updater.Repository` in [`Updater.cs`](RBX%20Alt%20Manager/Classes/Updater.cs).

## License and credits

The app is free to download and use, but it is not open source. The code is public to read, but you may not copy it, change it or build your own version. All rights reserved: see [LICENSE](LICENSE).

Versions up to 4.3.18 were released under the GNU General Public License v3.0, and those versions stay under it.

The project began as a fork of [ic3w0lf22/Roblox-Account-Manager](https://github.com/ic3w0lf22/Roblox-Account-Manager) 3.7.2. Its code has since been written new.

It uses these libraries: AvalonEdit, log4net, Microsoft WebView2, MoonSharp, Newtonsoft.Json, RestSharp, Sodium.Core and System.Management.

This project is not connected to Roblox Corporation.
