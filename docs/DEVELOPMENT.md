# Development

C# WinForms, .NET 10. `src/Core` has everything without a window, `src/App` the program, `tests` the tests and a demo server.

## Build
1. Install the .NET 10 SDK.
2. Create a folder `tools` in the main folder with `par2.exe` (par2cmdline-turbo), `UnRAR.exe` (7.13 or newer: older Windows versions let
   archives write outside the target folder), `7z.exe` and `7z.dll`. The release ZIP contains them.
3. Build and test:

       dotnet publish src/App/App.csproj -c Release -o release
       dotnet test tests/Core.Tests -c Release

   Some tests create RAR archives and need WinRAR in `C:\Program Files\WinRAR`.

`nzbleecher.exe --data <folder>` uses a separate profile, so tests do not touch your settings.
`tests/Demo` has a local news server and other test tools; the commands are described in `Program.cs`.

## Code map
| Path | Content |
|---|---|
| Core/NzbParser.cs, Model.cs | NZB to download |
| Core/Nntp.cs, YEnc.cs | Server connection, article decoder |
| Core/DownloadEngine.cs, FileHasher.cs | Queue, workers, retries, checksums while downloading |
| Core/QueueStore.cs, History.cs | Queue and history in SQLite |
| Core/Par2.cs, PostProcessor.cs, Unpacker.cs, Tools.cs | Check, repair, unpack |
| Core/SearchEngine.cs, SiteSearch.cs | Search engines |
| Core/HeaderSearch.cs, HeaderPool.cs, FoundPost.cs | Header search on the news server |
| Core/GroupList.cs, GroupUpdate.cs, HeaderLine.cs, HeaderStore.cs | Newsgroups and stored headers |
| Core/SavedSearch.cs, MatchStore.cs, App/MainForm.Watch.cs | DynaSearch (SavedSearch in the code) |
| App/MainForm*.cs | Main window, one file per tab |
| App/AppSettings.cs, SettingsDialog.cs | Settings: a new one needs a property and one line in the dialog |

## Life of a download
1. The NZB becomes a job. PAR2 recovery volumes are held back.
2. Workers lease articles. Every lease ends as done, missing or pending again, so nothing can get stuck.
3. The first archive file comes first; the known passwords are tested on it.
4. When all files are there, their checksums are compared with the PAR2 file list. If all match, nothing is read again.
5. Otherwise the needed recovery volumes are downloaded and par2 repairs the files.
6. Archives are unpacked into `_unpack`, then the result is moved up. The archives stay if anything fails.

## Rules worth knowing
- UnRAR prints "wrong password" for a RAR4 file that continues in the next volume, even when the password is right. Test RAR4 and RAR5.
- Addresses of Newznab results contain the user's API key: never log them.
- With `ClearEverything` no download name may stay on disk. A new place that stores names must be added to `ClearHistory`.
