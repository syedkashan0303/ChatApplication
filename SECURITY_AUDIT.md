# Security Audit Report — ARY News Chat (`SignalRMVC`)

> **Audit Date:** 2026-12-30  
> **Scope:** Source-level defensive security review of `Program.cs`, `appsettings.json`, `BasicChatHub.cs`, `Controllers/`, `CustomClasses/`, `Areas/Identity/`, `FreezeMonitor/`, and Razor views.  
> **Note:** No real credentials, passwords, or private server IP addresses are included in this document.

---

## Summary Table

| # | Severity | Finding | Location | Status |
|---|---|---|---|---|
| 1 | **Critical** | Stored XSS in chat messages & edited messages | `Views/Home/Index.cshtml` | **FIXED** |
| 2 | **Critical** | Missing `[Authorize]` & room/role/sender checks on `BasicChatHub` | `BasicChatHub.cs` | **FIXED** |
| 3 | **Critical** | Missing room membership check in `GetMessagesByRoom` | `Controllers/HomeController.cs` | **FIXED** |
| 4 | **Critical** | Hardcoded SQL Server `sa` credentials & `Encrypt = False` in config | `appsettings.json` | **Manual Action Required** |
| 5 | **High** | Current password not verified in `AccountController.ChangePassword` | `Controllers/AccountController.cs` | Open |
| 6 | **High** | Missing CSRF (`ValidateAntiForgeryToken`) protection & state-changing GET | `Controllers/*.cs` | Open |
| 7 | **High** | Account lockout disabled on login (`lockoutOnFailure: false`) | `Areas/Identity/Pages/Account/Login.cshtml.cs` | Open |
| 8 | **High** | Weak Identity password policy (digits/case/symbols disabled) | `Program.cs` | Open |
| 9 | **Medium** | Missing HSTS, explicit cookie `SecurePolicy`, security headers, `AllowedHosts: "*"` | `Program.cs`, `appsettings.json` | Open |
| 10 | **Medium** | Lock/Delete does not revoke active sessions; `UserListInGroup` includes deleted users | `Controllers/GroupController.cs` | Open |
| 11 | **Medium** | Manual/incorrect `NormalizedUserName` & `NormalizedEmail` in `AddUser` | `Controllers/GroupController.cs` | Open |
| 12 | **Medium** | Public `/Home/ping` exposes internals; raw `ex.Message` returned in some responses | `HomeController.cs`, `BasicChatHub.cs`, `GroupController.cs` | Open |
| 13 | **Medium** | Direct `_context.UserRoles` manipulation in `EditUser` without security stamp update | `Controllers/GroupController.cs` | Open |
| 14 | **Low** | DataProtection key directory lacks DPAPI encryption at rest (`D:\ChatAppKeys`) | `Program.cs` | Open |
| 15 | **Low** | Missing rate limiting on Login, ForgotPassword, and chat endpoints | `Program.cs` | Open |
| 16 | **Low** | Missing Subresource Integrity (`integrity`) on external CDN assets | `Views/Shared/_Layout.cshtml`, `Views/Home/Index.cshtml` | Open |

---

## Critical Findings

### 1. Stored XSS in Chat Messages — **FIXED**
- **Where:** `Views/Home/Index.cshtml` (`MessageEdited` listener, `renderMessage`, `saveEditMessage`, and `.copy-btn`)
- **Risk:** User-supplied message text and edited messages were inserted into the DOM via `.html(...)` without HTML escaping. An authenticated user could send HTML/JavaScript that executes in every recipient's browser (including Managers).
- **Fix Applied:**
  - Added `escapeHtmlText()` and `formatSafeMessageHtml()` helpers in `Views/Home/Index.cshtml`.
  - Escaped message text before converting newlines to `<br>` in `renderMessage`, `MessageEdited`, and `saveEditMessage`.
  - Kept raw message text (not HTML) in `data-content` attributes.
  - Updated `.copy-btn` to clone `.message-text`, strip `<i>(edited)</i>`, convert `<br>` to `\n`, and extract plain text via `.text()`.

### 2. Missing `[Authorize]` & Access Checks on `BasicChatHub` — **FIXED**
- **Where:** `BasicChatHub.cs`
- **Risk:**
  - The hub class lacked `[Authorize]`.
  - `ForceLogout()` could be invoked without role verification, broadcasting `RedirectToLogin` to `Clients.All`.
  - `JoinRoom(roomName)` and `SendMessageToRoom(...)` did not verify active `GroupUserMapping` membership, allowing unauthorized users to join or post into private rooms.
  - `GetUserRoles(userId)` and `BroadcastUnreadCount(...)` lacked authorization checks.
  - `SendMessageToRoom` and `SendMessageToUser` trusted client-supplied `user` string as sender name (spoofing).
  - `EditMessage` and `DeleteMessage` broadcast to client-supplied `roomName` instead of the persisted `message.GroupName` (and `DeleteMessage` on a personal message broadcast `MessageDeleted` to a client-supplied group).
- **Fix Applied:**
  - Added `[Authorize]` on `BasicChatHub`.
  - Restricted `ForceLogout()` and `BroadcastUnreadCount(...)` with `[Authorize(Roles = "Manager")]`.
  - Added `IsUserActiveMemberOfRoomAsync(...)` and enforced it in `JoinRoom`, `SendMessageToRoom`, and group `EditMessage`.
  - Restricted `GetUserRoles(userId)` to self or `Manager` role.
  - Derived `senderName` server-side from `Context.User?.Identity?.Name` (preserving method signatures for client compatibility).
  - Rejected `SendMessageToUser` when the target user does not exist or is soft-deleted (`IsDeleted`).
  - Used persisted `message.GroupName` for group edit/delete broadcasts and removed cross-group broadcast from personal `DeleteMessage`.

### 3. Group Messages Read Authorization Missing (`GetMessagesByRoom`) — **FIXED**
- **Where:** `Controllers/HomeController.cs`
- **Risk:** When `isRoom == true`, `GetMessagesByRoom` queried `ChatMessages` by `roomName` without verifying that the signed-in user belonged to that group. Any logged-in user could read any private room's history by supplying its name.
- **Fix Applied:** Added an active `GroupUserMapping` + non-deleted `ChatRoom` membership check before querying messages/reactions; non-members now receive `403 Forbidden` (`Forbid()`).

### 4. Hardcoded Database `sa` Credentials in `appsettings.json` — **Manual Action Required**
- **Where:** `appsettings.json` (`ConnectionStrings:AppDbContextConnection`)
- **Risk:** Active and commented connection strings contain plaintext SQL Server `sa` credentials (`[REDACTED]`) with `Encrypt = False`.
- **Recommended Action:**
  1. Rotate all SQL passwords immediately (both active and commented entries).
  2. Replace `sa` with a least-privilege SQL account scoped strictly to the application database.
  3. Move connection strings to environment variables, IIS app pool config, or a secrets manager (and `dotnet user-secrets` for local dev).
  4. Enable `Encrypt = True` with a valid SQL TLS certificate in production.
  5. Remove commented production strings and consider purging sensitive commits from git history.

---

## High Findings (Open)

### 5. Current Password Bypass in `AccountController.ChangePassword`
- **Where:** `Controllers/AccountController.cs` (`ChangePassword`)
- **Issue:** Generates a password reset token and resets the password without verifying the user's current password.
- **Recommendation:** Require `CurrentPassword` in the Profile modal and use `_userManager.ChangePasswordAsync(user, model.CurrentPassword, model.NewPassword)`.

### 6. Missing CSRF (`Antiforgery`) Protection & State-Changing HTTP GET
- **Where:** `Controllers/AccountController.cs`, `Controllers/GroupController.cs`, `Controllers/HomeController.cs`
- **Issue:** State-changing POST endpoints lack `[ValidateAntiForgeryToken]` / `[AutoValidateAntiforgeryToken]`, and `HomeController.UpdateTheme` mutates user theme state on an HTTP `GET`.
- **Recommendation:** Enable `AutoValidateAntiforgeryTokenAttribute` globally (sending the antiforgery token header in jQuery AJAX via `$.ajaxSetup`), and convert `UpdateTheme` to `[HttpPost]`.

### 7. Account Lockout Disabled on Login
- **Where:** `Areas/Identity/Pages/Account/Login.cshtml.cs`
- **Issue:** `PasswordSignInAsync(..., lockoutOnFailure: false)` prevents repeated failed logins from locking accounts, leaving login vulnerable to brute-force/credential stuffing.
- **Recommendation:** Set `lockoutOnFailure: true` and configure `IdentityOptions.Lockout` (e.g., `MaxFailedAccessAttempts = 5`, `DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15)`).

### 8. Weak Password Policy
- **Where:** `Program.cs` (`Configure<IdentityOptions>`)
- **Issue:** `RequireDigit`, `RequireUppercase`, `RequireLowercase`, `RequireNonAlphanumeric` are all `false`, and `RequiredUniqueChars = 0`.
- **Recommendation:** Enable stronger password complexity rules (e.g., require digit + upper/lower case, unique chars >= 4, and optionally a stronger minimum length).

---

## Medium Findings (Open)

### 9. Missing HSTS, Explicit Cookie `SecurePolicy`, Security Headers & `AllowedHosts: "*"`
- **Where:** `Program.cs`, `appsettings.json`
- **Recommendation:**
  - Add `app.UseHsts()` for non-Development environments.
  - Set `options.Cookie.SecurePolicy = CookieSecurePolicy.Always` on HTTPS production deployments.
  - Add middleware emitting `X-Content-Type-Options: nosniff`, `X-Frame-Options: SAMEORIGIN`, `Referrer-Policy: strict-origin-when-cross-origin`, and a baseline `Content-Security-Policy`.
  - Restrict `AllowedHosts` to actual domain(s) / server hostnames.

### 10. Active Sessions Not Revoked on Lock/Delete & Deleted Users Shown in `UserListInGroup`
- **Where:** `Controllers/GroupController.cs` (`LockUser`, `UnlockUser`, `DeleteUser`, `UserListInGroup`)
- **Recommendation:**
  - Call `await _userManager.UpdateSecurityStampAsync(user);` when locking or deleting users so existing cookies invalidate promptly (configure short `SecurityStampValidatorOptions.ValidationInterval`).
  - Filter `.Where(u => !u.IsDeleted)` in `UserListInGroup`.

### 11. Incorrect Manual `NormalizedUserName` / `NormalizedEmail` in `AddUser`
- **Where:** `Controllers/GroupController.cs` (`AddUser`)
- **Issue:** Manually assigns `NormalizedUserName = model.Email` and `NormalizedEmail = model.Email` instead of allowing `UserManager.CreateAsync` to normalize both values consistently in uppercase.
- **Recommendation:** Remove manual `NormalizedUserName` / `NormalizedEmail` assignments and let `UserManager` populate them.

### 12. Anonymous `/Home/ping` Telemetry & Verbose Error Messages
- **Where:** `Controllers/HomeController.cs` (`/Home/ping`), `BasicChatHub.cs`, `Controllers/GroupController.cs`
- **Recommendation:** Restrict `/Home/ping` (or return only minimal `{ status: "ok" }` anonymously) and log detailed exceptions server-side while returning generic messages to clients.

### 13. Direct `_context.UserRoles` Editing in `EditUser`
- **Where:** `Controllers/GroupController.cs` (`EditUser`)
- **Recommendation:** Use `_userManager.RemoveFromRolesAsync` / `_userManager.AddToRoleAsync` and update the user's security stamp when roles change.

---

## Low / Operational Findings (Open)

### 14. DataProtection Keys at Rest
- **Where:** `Program.cs` (`D:\ChatAppKeys`)
- **Recommendation:** Protect keys at rest on Windows using `.ProtectKeysWithDpapi()` (or certificate protection) and restrict folder NTFS ACLs strictly to the IIS app pool identity.

### 15. Rate Limiting
- **Where:** `Program.cs`
- **Recommendation:** Add ASP.NET Core 8 rate limiting (`AddRateLimiter`) on `/Identity/Account/Login`, `/Identity/Account/ForgotPassword`, and high-frequency API/chat actions.

### 16. Subresource Integrity (SRI) / Local Static Assets
- **Where:** `Views/Shared/_Layout.cshtml`, `Views/Home/Index.cshtml`
- **Recommendation:** Add SRI `integrity` + `crossorigin` attributes on external CDN assets or serve FontAwesome/Bootstrap Icons locally from `wwwroot/`.

---

## Existing Good Security Practices
- Parameterized EF Core queries and parameterized stored procedure execution (`sp_SortingChatUser`).
- Role-based authorization (`[Authorize(Roles = "Manager")]` / `[AdminOnly]`) on Diagnostics and Group management controllers.
- `HttpOnly`, `SameSite=Lax`, 8-hour sliding cookie expiration with `401` responses for `/hubs` and JSON calls.
- Strict allowlist + membership checks in `ToggleReaction`.
- Server-side validation and ownership checks in `TogglePin`, `SaveFontSize`, `EditMessage`, and `DeleteMessage`.
- Persisted DataProtection keys so cookies remain valid across app restarts.
- Automatic password masking on form submit in `wwwroot/js/site.js`.
