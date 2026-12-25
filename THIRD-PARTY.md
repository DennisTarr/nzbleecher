# Third-party software

nzbleecher itself is licensed under the GPL-3.0, see `LICENSE`. The licence texts of the parts below are in the folder `licenses`.

## Separate programs in the folder tools (release ZIP only)

They are unchanged and started as programs of their own.

| Program | Licence | Source |
|---|---|---|
| par2cmdline-turbo 1.5.0 (`par2.exe`) | GPL-2.0 | https://github.com/animetosho/par2cmdline-turbo, also attached to the release |
| 7-Zip 26.00 (`7z.exe`, `7z.dll`), Copyright (C) Igor Pavlov | LGPL-2.1, partly with the unRAR restriction, partly BSD | https://www.7-zip.org, also attached to the release |
| UnRAR 7.30 (`UnRAR.exe`), Copyright (C) Alexander Roshal | UnRAR freeware licence | https://www.rarlab.com |

UnRAR may not be used to develop a RAR compatible archiver or to re-create the RAR compression algorithm.

## Libraries inside nzbleecher.exe

| Library | Licence |
|---|---|
| MimeKit, Copyright (C) .NET Foundation and Contributors | MIT |
| BouncyCastle.Cryptography, Copyright (C) Legion of the Bouncy Castle Inc. | MIT |
| Microsoft.Data.Sqlite, System.IO.Hashing, System.Security.Cryptography.ProtectedData, Copyright (C) Microsoft Corporation | MIT |
| SQLitePCLRaw, Copyright 2014-2023 SourceGear, LLC | Apache-2.0 |
| SQLite | Public domain |

## Based on

The NZB search follows NZB Monkey Go and nntpDirectSearch by Tensai75. Search addresses, patterns and the link rules come from there,
the code was written anew.

- https://github.com/Tensai75/nzb-monkey-go
- https://github.com/Tensai75/nntpDirectSearch

MIT License

Copyright (c) 2023 Tensai

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
