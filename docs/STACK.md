# Tech Stack — ARY News Chat (`SignalRMVC`)

> Exact versions verified from `SignalRMVC.csproj` and static asset files. No secrets or connection strings are stored here.

## Runtime & Frameworks
- **Backend:** ASP.NET Core MVC + Razor Pages + SignalR on **.NET 8.0 (`net8.0`)**
- **Frontend:** Razor Views (`.cshtml`), Bootstrap 5, jQuery (`wwwroot/lib/jquery/dist/jquery.min.js` v3.6.0), DataTables, Toastr, local FontAwesome Free **6.7.2** (`wwwroot/fontawesome-free-6.7.2-web/`), SignalR JS client (`wwwroot/js/signalr.min.js`)
- **Database:** Microsoft SQL Server (connection configured via `ConnectionStrings:AppDbContextConnection` — exact server edition in production: TBD)
- **ORM / Data Access:** Entity Framework Core (**SQL Server** `8.0.8`, **Tools** `8.0.11`) + parameterized `Microsoft.Data.SqlClient` for stored procedures (`sp_SortingChatUser`, `sp_ArchiveOldChatData`)
- **Authentication & Security:** ASP.NET Core Identity (`Microsoft.AspNetCore.Identity.EntityFrameworkCore` `8.0.8`, `Microsoft.AspNetCore.Identity.UI` `8.0.8`), cookie auth (HttpOnly, SameSite=Lax, Secure in non-Dev, 8h sliding expiration), global Antiforgery CSRF validation, ASP.NET Core 8 `AddRateLimiter` + in-memory SignalR per-user limiter, DataProtection keys (`D:\ChatAppKeys`, Windows DPAPI `protectToLocalMachine: true`)
- **Scheduling:** Quartz.NET (`Quartz.AspNetCore` `3.13.1`, single-thread in-memory store, daily `03:10` Pakistan Standard Time)
- **Logging & Diagnostics:** Serilog (`Serilog.AspNetCore` `9.0.0`, `Serilog.Sinks.File` `7.0.0` rolling daily logs in `Logs/` with 15-day retention) + built-in `FreezeMonitor` + optional `Procdump` (`0.0.1`)
- **Hosting:** IIS / Kestrel (`APP_POOL_ID` detected for IIS restart handling)

## Exact NuGet Package Versions (`SignalRMVC.csproj`)
| Package | Version |
|---|---|
| `Microsoft.AspNetCore.Identity.EntityFrameworkCore` | `8.0.8` |
| `Microsoft.AspNetCore.Identity.UI` | `8.0.8` |
| `Microsoft.EntityFrameworkCore.SqlServer` | `8.0.8` |
| `Microsoft.EntityFrameworkCore.Tools` | `8.0.11` |
| `Procdump` | `0.0.1` |
| `Quartz.AspNetCore` | `3.13.1` |
| `Serilog.AspNetCore` | `9.0.0` |
| `Serilog.Sinks.File` | `7.0.0` |

## Common Commands
- **Build:** `dotnet build` (or `dotnet build --no-restore`)
- **Run (Development):** `dotnet run --launch-profile https` (`https://localhost:7168`, `http://localhost:5238`)
- **Test:** TBD *(no permanent unit/integration test project exists in `SignalRMVC.sln` yet)*
- **Database Schema Updates:** Run standalone SQL scripts under `Scripts/` (do **not** run `dotnet ef database update` on the live DB per script comment in `Scripts/2026-07_reactions_pinned_fontsize.sql`).

## External Services
- Optional SMTP server for `FreezeMonitor` alert emails (configured via `FreezeMonitor:SMTP` options; disabled unless configured via deployment env vars).

## Unknowns (TBD)
- Exact production SQL Server version/edition and TLS certificate setup.
- Whether production runs behind a reverse proxy (IIS ARR / Nginx / Cloudflare) requiring `ForwardedHeadersOptions`.
- CI/CD pipeline configuration and automated test suite strategy.
