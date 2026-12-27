# nzbleecher

A Usenet client for Windows: NZB downloader, search and newsgroup browser in one program, with the dense classic layout of the old newsreaders.

**Beta.** It is in daily use, but so far on few computers and with few news servers. Please report what does not work.

![Downloads](docs/downloads.png)

## Highlights

### Click an NZB link, get the download
nzbleecher has the idea of [NZB Monkey Go](https://github.com/Tensai75/nzb-monkey-go) built in, and takes it further. Click an `nzblnk:` link in the browser and the rest happens by itself:
1. All your search engines are asked at the same time. The first complete result wins.
2. Nothing found? Then it **searches the headers on your own news server**. It takes samples instead of reading everything, like in a game of Battleship: after a hit it reads around it until the post is complete.
3. The date in the link is wrong? It looks further back by itself. In one test, a post uploaded days before the date in its link was found in 34 seconds, after reading 3 of 117 million headers.
4. The download starts, and the password from the link is used for unpacking.

No second program, no hand-over between tools. Switch it on in Settings > NZB search.

### PAR check without the wait
Files are checked **while they download**. When the last article arrives, the result is already known, so an intact download goes straight to unpacking instead of being read from disk all over again. If something is damaged, only as much repair data as needed is downloaded, and the fast par2cmdline-turbo repairs it.

### Wrong password? You know after the first file
The first archive file is downloaded first and tested with all passwords you have, usually in a fraction of a second per password. If none fits, the download **pauses before the rest is wasted**. Enter the password and it continues by itself. Passwords from links and NZB files are collected automatically. (Some older RAR files and split 7z or ZIP archives cannot be tested early; they are tested at the end.)

### Dead posts stop early
Missing articles are shown in red in the progress bar. When a post is gone from your servers and cannot be repaired, the download stops, tells you why, and the next one gets its turn.

### DynaSearch
Save a search and nzbleecher repeats it for you, also from the tray. New posts are listed or downloaded, without duplicates of what you already have.

## Everything it does

**Downloading**
- NZB files by drag and drop, from a watched folder, or by opening them; `nzblnk:` links from the browser
- Several news servers in order of priority. Backup servers are only asked for articles the first one does not have
- Checks, repairs and unpacks by itself (RAR, 7z, ZIP, TAR and others)
- One password list for all archives, with import from text files
- Continues where it stopped after a restart or a crash

**Finding**
- Word search on NZBIndex, Binsearch, NZBKing (needs a free account there, very long retention) and your own Newznab indexers
- `nzblnk:` links with search engines and header search
- DynaSearch for searches that repeat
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
4. Drop an NZB file into the window, or switch on NZB links in Settings > NZB search and click one in your browser.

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
