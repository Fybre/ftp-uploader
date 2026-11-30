# Third-party components

FTP Uploader uses the WinSCP .NET assembly and a separate WinSCP executable, distributed through the WinSCP NuGet package. The .NET assembly is licensed under MPL 2.0; the WinSCP executable is licensed under GNU GPL v3 or later. Their license texts are included in the installer's `licenses` directory. Source for these unmodified components is available from the WinSCP project; see the links below. Redistribution must preserve the relevant notices and source-availability obligations.

- WinSCP licensing and source: https://winscp.net/eng/docs/license
- WinSCP source: https://github.com/winscp/winscp
- .NET runtime and Microsoft libraries: https://github.com/dotnet/runtime/blob/main/LICENSE.TXT
- Microsoft.Data.Sqlite: https://github.com/dotnet/efcore
- SQLitePCLRaw: https://github.com/ericsink/SQLitePCL.raw
- SQLite: https://www.sqlite.org/copyright.html

Python packages used by the optional protocol-test harness are development dependencies only and are not included in the published application.
