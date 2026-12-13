# SQL Server Index DDL Monitor

Author: [Yoni Sade](https://linkedin.com/in/yonisade)

Developed with the help of [Claude Code](https://claude.com/claude-code), Anthropic's AI coding assistant.

This SSMS tool window monitors active index builds, rebuilds and reorganizes (`CREATE INDEX`, `ALTER INDEX ... REBUILD` / `REORGANIZE`, and `ALTER TABLE` statements that add or rebuild indexes). Open it from **Tools > Index DDL Monitor**. It has no connection form of its own: it monitors every SQL Server instance you are connected to in **Object Explorer**, using the same sign-in, and picks up connections you add or close on the next refresh. Automatic refresh can be set to 2, 5, 10, 30, or 60 seconds, or disabled with **Manual**.

The login needs permission to read the server monitoring DMVs: `VIEW SERVER STATE` on SQL Server 2019 and earlier, or `VIEW SERVER PERFORMANCE STATE` on SQL Server 2022 and later. Row counts and operator progress also require lightweight query profiling to be emitting profile rows; the window warns when profile data is unavailable.

The extension compiles against SSMS's own assemblies (`SqlWorkbench.Interfaces`, `Microsoft.SqlServer.ConnectionInfo`, `Microsoft.Data.SqlClient`) and does not ship them. By default they are read from the SSMS 22 install folder; pass `/p:SsmsIdeDir=<path to Common7\IDE\>` for another location.

Build on Windows with the .NET SDK, Visual Studio SDK build tools, and MSBuild:

```powershell
msbuild .\IndexDDLMonitor.csproj /restore /p:Configuration=Release
```

The VSIX is written to `bin\Release\net472\IndexDDLMonitor.vsix`.

## Disclaimer

This tool only reads. It runs `SELECT` queries against SQL Server's dynamic management views (`sys.dm_exec_requests`, `sys.dm_exec_query_profiles`, `sys.dm_tran_locks` and related views). It never changes data, schema or server settings, and never kills or interrupts sessions. Each refresh adds a small monitoring load to every connected server; choose a longer refresh interval or **Manual** on busy production servers. Plan snapshots are saved as `.sqlplan` files in your Windows temp folder (`%TEMP%\IndexDDLMonitor`) and can contain query text.

This software is provided "as is", without warranty of any kind, and you use it at your own risk. The author is not liable for any damage, data loss, downtime or other harm arising from its use. See sections 15 and 16 of the [license](LICENSE.txt).

## License

Copyright (C) 2026 Yoni Sade.

Index DDL Monitor is free and open source software, licensed under the [GNU General Public License version 3](LICENSE.txt) (GPL-3.0), with two additional terms under section 7 of the license (see [ADDITIONAL_TERMS.txt](ADDITIONAL_TERMS.txt)):

- **Author attribution:** copies and modified versions must keep "Created by Yoni Sade" in the About dialog, or an equivalent place in the user interface.
- **Origin:** modified versions must be marked as changed, and must not be presented as the original Index DDL Monitor or as made or endorsed by Yoni Sade.

You may use it free of charge for any purpose, including at work. If you share it, modified or not, you must share it under the same license, with its source code.

## Release history

- **1.0** (2026-12-12): Initial release. Monitors index builds, rebuilds and reorganizes on every server connected in Object Explorer.
