# nzbleecher

A Usenet client for Windows: NZB downloader, search and newsgroup browser in one program, with the dense classic layout of the old newsreaders.

**Beta.** It is in daily use, but so far on few computers and with few news servers. Please report what does not work.

![Downloads](docs/downloads.png)

## What it does

**Downloading**
- NZB files by drag and drop, from a watched folder, or by opening them; `nzblnk:` links from the browser
- Several news servers in order of priority. Backup servers are only asked for articles the first one does not have
- Files are checked while they download, so an intact download needs no separate PAR2 check afterwards
- Downloads only as much repair data as needed, then repairs and unpacks (RAR, 7z, ZIP, TAR and others)
- Tests your archive passwords on the first archive file and pauses if none fits, before the rest is downloaded
- Shows missing articles, and stops early when a post is gone from your servers
- Continues where it stopped after a restart or a crash

**Finding**
- Word search on NZBIndex, Binsearch and your own Newznab indexers
- `nzblnk:` links: asks the search engines first, then searches the headers on your news server
- DynaSearch: repeats a search at intervals and lists or downloads new posts
- Newsgroup browser: subscribe to groups, read headers, filter, preview, download

**The rest**
- Speed limit, speed graph, tray icon, download history with a warning before you download something twice
- Server and archive passwords are stored encrypted for your Windows account
- No account, no advertising, no usage data

![Search](docs/search.png)

## Install

You need 64-bit Windows 10 or 11, the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0) and an account with a Usenet provider.

1. Download the ZIP from [Releases](../../releases) and unpack it to a folder of your choice. Keep the `tools` folder next to `nzbleecher.exe`.
2. Start `nzbleecher.exe`. The program is not signed, so Windows may warn about an unknown publisher.
3. On first start it asks for your news server: address, user name, password and the number of connections your provider allows. More servers can be added in the **Manager** tab.
4. Drop an NZB file into the window.

**To update**, close the program completely (right-click the tray icon > Close) and replace the files.
**To remove it**, delete the folder and `%APPDATA%\nzbleecher`, which holds the settings, queue and history. If you switched on NZB links or files in the settings, switch them off there first.

## Good to know

- **Newznab:** tested with a simulated indexer only. Reports about real ones are welcome.
- **DynaSearch** asks only your Newznab indexers by default. NZBIndex and Binsearch are free sites that ask automated programs to hold back. You can allow them in Settings > DynaSearch; please use long intervals.
- **Archive passwords** are passed to the unpacker on its command line, where other programs of the same Windows user can see them while it runs.
- **Not supported:** posting, uuencode, archives inside archives.

## Build it yourself

See [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md).

## Legal

nzbleecher does not provide any content or Usenet access. What you download is your responsibility; respect copyright and the terms of your provider and of the search sites.

This is an independent project. It is not connected to or endorsed by NewsLeecher or any other product named here.

## Licence

[GPL-3.0](LICENSE). Bundled programs and libraries have their own licences, see [THIRD-PARTY.md](THIRD-PARTY.md).
