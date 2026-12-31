# Project Detail — ARY News Chat (`SignalRMVC`)

## Project Idea and Goal
Internal real-time web chat application for ARY News staff supporting group rooms, one-to-one personal messaging, replies, reactions, pinned chats, user/group administration, and built-in operational diagnostics (`FreezeMonitor`).

## Scope
- **In Scope:**
  - Group chat rooms and personal (1-to-1) messaging via SignalR (`BasicChatHub`).
  - Unread message badges/counters, message editing with edit logs, soft-deletion with confirmation modal, replies, emoji reactions, per-user font size, dark/light theme, and up to 3 pinned chats per user.
  - Role-based administration (`Manager` role): group CRUD, inline rename, membership mapping, user CRUD, lock/unlock, soft-delete, chat history modal, and Diagnostics dashboard.
  - Scheduled daily chat archiving (`Quartz.NET` + `sp_ArchiveOldChatData`) and FreezeMonitor health/alerting telemetry.
- **Out of Scope:**
  - Public self-registration (registration is strictly restricted to `Manager`).
  - End-user self-service account deletion (`/Identity/Account/Manage/DeletePersonalData` is disabled).

## Confirmed Requirements
- Personal chats use `Clients.User(...)` and do **not** call SignalR `JoinRoom` / `LeaveRoom`.
- Group chats require active `GroupUserMapping` membership and non-deleted `ChatRoom` for joining, reading, sending, editing, deleting, and reacting.
- Account lockout is enabled by default for all active users: 5 failed password attempts permanently lock the account (`TimeSpan.FromDays(36500)`) until a `Manager` unlocks it (`UnlockUser` preserves `LockoutEnabled = true`).
- Only `Manager` role can create users (`/Group/AddUser` and `/Identity/Account/Register`).
- `/Identity/Account/Manage/*` routes are restricted to `ManagerOnly`; `/Identity/Account/Manage/DeletePersonalData` is blocked (`403 Forbid`) for everyone.
- Locking/deleting a user or modifying group membership/name immediately synchronizes or revokes live SignalR connections.
- Deleting a room, unassigning a user from a room, or deleting a user automatically removes affected `UserPinnedChats` rows.
- Max message length is `8000` characters for send and edit.
- Global CSRF protection (`AutoValidateAntiforgeryTokenAttribute`) is active; rate limiting protects auth POSTs, `/Home/GetMessagesByRoom`, `/diagnostics/browser`, and SignalR hub write methods.

## Missing Details / Deferred Items
- **Phase C (`[H-01]`):** Update `Scripts/sp_ArchiveOldChatData.sql` to add `ChatMessageReactions_Archive` and resolve the `ReplyToMessageId` self-referencing FK constraint before deleting archived `ChatMessages`. *(Confirm live DB FK state and whether `Id = 0` exists before running.)*
- **Phase D Deferred (`[C-01]`):** Rotate SQL Server credentials out of `appsettings.json`, replace `sa` with a least-privilege SQL account, move to environment variables / `user-secrets`, and enable `Encrypt=True`.
- **Phase D Deferred (`[H-05]`):** Strengthen Identity password complexity rules in `Program.cs` and align `ResetPassword.cshtml.cs` `MinimumLength` (`6` → `8`).
- **`[L-03]`:** Configure `ForwardedHeadersOptions` only if deployed behind a trusted reverse proxy (IIS ARR / Nginx / Cloudflare).
- Confirm whether `SignalRMVC.csproj` EF Core package versions (`8.0.8` runtime vs `8.0.11` tools) should be aligned.

## Decisions
- Kept `BasicChatHub.JoinRoom` membership verification intact and fixed client-side `Views/Home/Index.cshtml` to invoke `JoinRoom` / `LeaveRoom` only for group chats.
- Used `TimeSpan.FromDays(36500)` for permanent lockout (safe within SQL Server `datetimeoffset` range) so locked accounts never auto-unlock.
- Enforced `ProtectKeysWithDpapi(protectToLocalMachine: true)` on Windows so DataProtection keys are encrypted at rest without failing when IIS `Load User Profile = False`.
- Kept `/Home/ping` returning `{ status: "healthy", timestamp }` (`200 OK`) anonymously and full diagnostics only for `Manager` role to avoid info disclosure and false 500 alerts during quiet hours.
- Replaced Cloudflare FontAwesome CDN with local `wwwroot/fontawesome-free-6.7.2-web/css/all.min.css` and removed duplicate `jquery-3.6.4.min.js` in `_Layout.cshtml`.
- Untracked `bin/`, `obj/`, and historical `Logs/log-2026*.txt` from Git index while keeping files on disk.

## Module Map
| Module | Purpose | Key Files | Data Owned | Dependencies |
|---|---|---|---|---|
| **Auth & Identity** | Login, lockout, password change, logout, Manager-only user registration, Manage route lockdown | `Areas/Identity/Pages/Account/*.cs`, `Controllers/AccountController.cs`, `CustomClasses/AdminOnlyAttribute.cs`, `Program.cs` | `AspNetUsers`, `AspNetRoles`, `AspNetUserRoles`, `UserLoginLogs` | ASP.NET Core Identity, EF Core |
| **Real-Time Chat Hub** | Group & 1-to-1 messaging, replies, reactions, edit/delete, unread counts, live connection tracking, hub rate limiting | `BasicChatHub.cs`, `CustomClasses/LoggingHubFilter.cs`, `Views/Home/Index.cshtml` | `ChatMessages`, `UsersMessage`, `ChatMessageReadStatuses`, `UsersMessageReadStatus`, `ChatMessageReactions`, `EditedMessagesLog`, `ChatLogs` | SignalR, `AppDbContext`, `SignalRHealthService`, `HubDiagnosticsService` |
| **Home & Chat API** | Workspace view, paginated message loading, room list (`sp_SortingChatUser`), theme, font size, pinned chats, keep-alive, ping | `Controllers/HomeController.cs`, `Views/Shared/_Layout.cshtml`, `Views/Shared/_UserProfileModal.cshtml` | `UserPinnedChats`, user theme & font size prefs | `AppDbContext`, SQL Server SP |
| **Group & User Admin** | Manager-only group CRUD, inline rename, member mapping, user CRUD, lock/unlock/soft-delete, chat history, live SignalR sync | `Controllers/GroupController.cs`, `Views/Group/*.cshtml` | `ChatRoom`, `GroupUserMapping` | `UserManager`, `IHubContext<BasicChatHub>`, `AppDbContext` |
| **FreezeMonitor & Diagnostics** | Health sampling, SQL ping, hub/DB metrics, incident capture, optional ProcDump/SMTP alerts, browser telemetry, restart control | `FreezeMonitor/**`, `Controllers/AdminDiagnosticsController.cs`, `Views/AdminDiagnostics/Index.cshtml`, `wwwroot/js/freeze-monitor.js` | `Incidents/` JSON bundles | `IOptionsMonitor`, Serilog |
| **Scheduled Archiving** | Daily background job (`03:10` PKT) executing `sp_ArchiveOldChatData` | `CustomClasses/DailyDatabaseJob.cs`, `CustomClasses/DatabaseJobService.cs`, `Scripts/sp_ArchiveOldChatData.sql` | Archive tables (`*_Archive`) | Quartz.NET, `SqlConnection` |

## Conventions and Rules
- Always use parameterized EF Core queries or parameterized SQL commands; never concatenate user input into SQL.
- Escape user-controlled content in DOM (`escapeHtmlText`, `formatSafeMessageHtml`, `.text()`, `.val()`) and email HTML (`WebUtility.HtmlEncode`).
- Do not expose raw `ex.Message` or stack traces to clients; log full details server-side via Serilog.
- Keep `bin/`, `obj/`, and `Logs/` out of Git.
- Never store secrets, passwords, API keys, or connection strings in documentation.

## Change Log
- **2026-12-31:** Phase D (partial — deferred `C-01` SQL credentials & `H-05` password policy): enabled Windows DPAPI (`protectToLocalMachine: true`) for DataProtection keys in `Program.cs`, and created `docs/PROJECT-DETAIL.md` and `docs/STACK.md`.
- **2026-12-31:** Chat UI: replaced browser `confirm()` on message delete with styled `#deleteMessageModal` in `Views/Home/Index.cshtml`.
- **2026-12-31:** Phase B hardening: fixed Group inline-edit DOM XSS, `toastr.error`, and `setTimeout` reload bug (`Views/Group/Index.cshtml`); HTML-encoded `EmailNotificationService.BuildHtmlBody`; added `MaxMessageLength = 8000` + empty checks, `GetMessagesByRoom` bounds (`skipRecords >= 0`, `chunkRecords` `1..50`), and `DiagnosticsClientController` payload caps; blocked editing deleted messages, synced personal edits to sender tabs, verified `ReceiverId` on personal delete, filtered `!room.isDelete` in `JoinAllUserMappedGroups`; removed duplicate jQuery & switched FontAwesome to local files in `_Layout.cshtml`; restricted `/Home/ping` telemetry to `Manager`; untracked historical `Logs/log-2026*.txt`.
- **2026-12-31:** Phase A hardening: restricted `/Identity/Account/Manage/*` to `ManagerOnly` and blocked `DeletePersonalData` (`403 Forbid`); added live SignalR connection/group tracking + `EnsureCallerIsActiveAsync` revocation in `BasicChatHub`; wired live revocation/rename/delete/membership sync in `GroupController` + `Index.cshtml`; fixed `EditUser` (`!IsDeleted` + `UserManager` role change + `UpdateSecurityStampAsync`), `AddUser` normalization, and `UserListInGroup` `!IsDeleted` filter.
- **2026-12-31:** Pinned chat cleanup: auto-deleted orphan `UserPinnedChats` on room delete, user delete, and group unassign (`GroupController.cs`) plus self-heal cleanup inside `HomeController.TogglePin`.
- **2026-12-31:** Security hardening & Git cleanup: removed stale `.git/index.lock`, cleaned `.gitignore` and untracked 2,359 `bin/`/`obj/` files; made `BasicChatHub.GetUserId`/`LogAsync` private; added duplicate checks to `GroupController.CreateGroup`/`EditInline`; stripped raw `ex.Message` leaks (`GlobalExceptionMiddleware`, `GroupController`, `BasicChatHub`); added HTTP + SignalR per-user rate limiting (`Program.cs`, `BasicChatHub.cs`).
- **2026-12-31:** Lockout & registration fixes: configured permanent lockout (`TimeSpan.FromDays(36500)`) + 1-min `SecurityStampValidatorOptions.ValidationInterval` + login/auth IP rate limiting (`Program.cs`); fixed `UnlockUser` to keep `LockoutEnabled = true`, added self-lock/delete guards + `UpdateSecurityStampAsync` (`GroupController.cs`), updated `UserList.cshtml` check; enforced default `LockoutEnabled` + pre-check `IsDeleted` + IP/user logging (`Login.cshtml.cs`); restricted `RegisterModel` to `Manager` role; fixed `AdminOnlyAttribute` null-safety.
- **2026-12-31:** Personal chat regression fix: updated `Views/Home/Index.cshtml` to call `JoinRoom`/`LeaveRoom` only for group chats (`isRoom === true`) across click handler, `autoJoinFirstRoom`, `onreconnected`, and `retryConnect`.
- **2026-12-30:** Initial security commits (`6e0ed43`, `432de82`): added `[Authorize]` & membership checks on `BasicChatHub` and `GetMessagesByRoom`, fixed stored chat XSS, enabled global CSRF, required `CurrentPassword` for password change, enabled `lockoutOnFailure: true`, converted `UpdateTheme` to POST, added HSTS/security headers, and restricted `AllowedHosts`.
