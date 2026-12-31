using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using SignalRMVC.Areas.Identity.Data;
using SignalRMVC.CustomClasses;
using SignalRMVC.Models;
using System.Security.Claims;

namespace SignalRMVC.Controllers
{
    public class GroupController : Controller
    {
        private readonly AppDbContext _context;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly IHubContext<BasicChatHub> _hubContext;
        private readonly ILogger<GroupController> _logger;

        public GroupController(
            AppDbContext context,
            UserManager<ApplicationUser> userManager,
            IHubContext<BasicChatHub> hubContext,
            ILogger<GroupController> logger)
        {
            _context = context;
            _userManager = userManager;
            _hubContext = hubContext;
            _logger = logger;
        }

        #region Group

        // GET: Group
        [AdminOnly]
        public async Task<IActionResult> Index()
        {
            var groups = await _context.ChatRoom
                .AsNoTracking()
                .Where(x => !x.isDelete)
                .ToListAsync();

            return View(groups);
        }

        [AdminOnly]
        [HttpGet]
        public async Task<JsonResult> Details(int id)
        {
            var chatRoom = await _context.ChatRoom.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);

            if (chatRoom == null)
                return Json(new { success = false, message = "Chat room not found." });

            return Json(new { success = true, Name = chatRoom.Name });
        }

        [HttpPost]
        [AdminOnly]
        public async Task<JsonResult> EditInline([FromBody] ChatRoom model)
        {
            try
            {
                if (model == null || model.Id <= 0 || string.IsNullOrWhiteSpace(model.Name))
                    return Json(new { success = false, message = "Invalid group data." });

                var chatRoom = await _context.ChatRoom.FirstOrDefaultAsync(x => x.Id == model.Id);

                if (chatRoom == null)
                    return Json(new { success = false, message = "Chat room not found." });

                var oldName = chatRoom.Name?.Trim();
                var newName = model.Name.Trim();

                if (string.IsNullOrWhiteSpace(oldName))
                    return Json(new { success = false, message = "Invalid existing group name." });

                if (!string.Equals(oldName, newName, StringComparison.Ordinal))
                {
                    var duplicateExists = await _context.ChatRoom
                        .AsNoTracking()
                        .AnyAsync(x => x.Id != model.Id && !x.isDelete && x.Name.ToLower() == newName.ToLower());

                    if (duplicateExists)
                        return Json(new { success = false, message = "Group name already exists." });

                    // ✅ FAST: bulk rename messages without loading into memory
                    await _context.ChatMessages
                        .Where(m => m.GroupName == oldName)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.GroupName, newName));

                    chatRoom.Name = newName;
                    await _context.SaveChangesAsync();

                    // Live-migrate connected SignalR clients from oldName -> newName
                    await MigrateLiveGroupRenameAsync(model.Id, oldName, newName);
                }

                return Json(new { success = true, message = "Changes saved successfully." });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ EditInline failed | GroupId={GroupId}", model?.Id);
                return Json(new { success = false, message = "Error saving changes." });
            }
        }

        [AdminOnly]
        [HttpPost]
        public async Task<IActionResult> CreateGroup([FromBody] ChatRoom model)
        {
            try
            {
                var trimmedName = model?.Name?.Trim();
                if (string.IsNullOrWhiteSpace(trimmedName))
                    return BadRequest(new { success = false, message = "Group name is required." });

                // ✅ Duplicate group name check (trimmed + case-insensitive)
                var alreadyExists = await _context.ChatRoom
                    .AsNoTracking()
                    .AnyAsync(x => !x.isDelete && x.Name.ToLower() == trimmedName.ToLower());
                if (alreadyExists)
                    return BadRequest(new { success = false, message = "Group name already exists." });

                var group = new ChatRoom
                {
                    Name = trimmedName,
                    isDelete = false,
                    CreatedOn = DateTime.Now
                };

                var userId = GetUserId();
                _context.ChatRoom.Add(group);
                await _context.SaveChangesAsync(); // 👈 pehle save

                var groupUserMapping = new GroupUserMapping
                {
                    UserId = userId,
                    GroupId = group.Id,
                    Active = true,
                    AddedBy = userId,
                    RemovedBy = "0",
                    CreatedOn = DateTime.Now
                };

                _context.GroupUserMapping.Add(groupUserMapping);
                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = "Group created successfully!",
                    groupId = group.Id
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ CreateGroup failed");
                return StatusCode(500, new { success = false, message = "Error creating group." });
            }
        }

        [HttpPost]
        [AdminOnly]
        public async Task<IActionResult> Delete(int id)
        {
            try
            {
                var chatRoom = await _context.ChatRoom.FirstOrDefaultAsync(x => x.Id == id);

                if (chatRoom == null)
                    return Json(new { success = false, message = "Chat room not found." });

                var roomName = chatRoom.Name;
                if (!string.IsNullOrWhiteSpace(roomName))
                {
                    // ✅ FAST: mark messages deleted without loading into memory
                    await _context.ChatMessages
                        .Where(m => m.GroupName == roomName)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsDelete, true));
                }

                chatRoom.isDelete = true;
                await _context.SaveChangesAsync();

                // Remove pins referencing this deleted room for all users
                var roomIdText = id.ToString();
                await _context.UserPinnedChats
                    .Where(p => p.IsRoom && p.TargetId == roomIdText)
                    .ExecuteDeleteAsync();

                // Notify & unsubscribe live SignalR connections in this deleted group
                if (!string.IsNullOrWhiteSpace(roomName))
                {
                    await RevokeLiveGroupAsync(roomName);
                }

                return Json(new { success = true, message = "Chat room deleted successfully." });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ Delete group failed | GroupId={GroupId}", id);
                return Json(new { success = false, message = "Error deleting chat room." });
            }
        }

        [AdminOnly]
        [HttpGet]
        public async Task<IActionResult> UserChatHistory(string id)
        {
            var chatList = new List<ChatHistory>();

            try
            {
                var user = await _context.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);

                if (user != null)
                {
                    chatList = await _context.ChatMessages
                        .AsNoTracking()
                        .Where(x => x.SenderId == id)
                        .OrderByDescending(x => x.CreatedOn)
                        .Select(u => new ChatHistory
                        {
                            Id = u.Id,
                            Chat = u.Message,
                            GroupName = u.GroupName,
                            Date = u.CreatedOn.HasValue ? u.CreatedOn.Value.ToString("dd-MM-yyyy") : ""
                        })
                        .ToListAsync();
                }

                return Json(chatList);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ UserChatHistory failed | UserId={UserId}", id);
                return Json(chatList);
            }
        }

        #endregion

        #region User

        [AdminOnly]
        public async Task<IActionResult> UserList()
        {
            var currentUserId = GetUserId();

            var userRoles = from role in _context.Roles
                            join userRole in _context.UserRoles on role.Id equals userRole.RoleId
                            select new
                            {
                                UserId = userRole.UserId,
                                RoleName = role.Name
                            };

            var userList = await _userManager.Users
                .AsNoTracking()
                .Where(x => !x.IsDeleted)
                .Select(u => new UserViewModel
                {
                    Id = u.Id,
                    UserName = u.FullName,
                    Email = u.Email,
                    LoginName = u.UserName,
                    RoleName = userRoles.Any() ? userRoles.FirstOrDefault(x => x.UserId == u.Id).RoleName : "",
                    IsCurrentUser = (currentUserId == u.Id),
                    PhoneNumber = u.PhoneNumber,
                    LockoutEnd = u.LockoutEnd,
                    LockoutEnabled = u.LockoutEnabled,
                    AccessFailedCount = u.AccessFailedCount
                })
                .ToListAsync();

            return View(userList);
        }

        [HttpPost]
        [AdminOnly]
        public async Task<IActionResult> LockUser(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return Json(new { success = false, message = "User ID is required." });

            if (userId == GetUserId())
                return Json(new { success = false, message = "You cannot lock your own account." });

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return Json(new { success = false, message = "User not found." });

            user.LockoutEnabled = true;
            user.LockoutEnd = DateTimeOffset.UtcNow.AddYears(100);

            var result = await _userManager.UpdateSecurityStampAsync(user);
            if (!result.Succeeded)
                return Json(new { success = false, message = "Could not lock user." });

            await RevokeLiveUserSessionAsync(userId, "Your account has been locked by an administrator.");

            return Json(new { success = true, message = "User locked" });
        }

        [HttpPost]
        [AdminOnly]
        public async Task<IActionResult> UnlockUser(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                return Json(new { success = false, message = "User ID is required." });

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null)
                return Json(new { success = false, message = "User not found." });

            user.LockoutEnabled = true;
            user.LockoutEnd = null;
            user.AccessFailedCount = 0;

            var result = await _userManager.UpdateAsync(user);
            if (!result.Succeeded)
                return Json(new { success = false, message = "Could not unlock user." });

            return Json(new { success = true, message = "User unlocked" });
        }

        [HttpPost]
        [AdminOnly]
        public async Task<IActionResult> DeleteUser(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return Json(new { success = false, message = "User ID is required." });

            if (id == GetUserId())
                return Json(new { success = false, message = "You cannot delete your own account." });

            var user = await _userManager.FindByIdAsync(id);
            if (user == null)
                return Json(new { success = false, message = "User not found." });

            user.IsDeleted = true;
            user.LockoutEnabled = true;
            user.LockoutEnd = DateTimeOffset.UtcNow.AddYears(100);

            var result = await _userManager.UpdateSecurityStampAsync(user);
            if (!result.Succeeded)
                return Json(new { success = false, message = "Could not delete user." });

            // Remove all pins owned by this user or targeting this user
            await _context.UserPinnedChats
                .Where(p => p.UserId == id || (!p.IsRoom && p.TargetId == id))
                .ExecuteDeleteAsync();

            await RevokeLiveUserSessionAsync(id, "Your account has been deactivated.");

            return Json(new { success = true, message = "User deleted" });
        }

        [AdminOnly]
        public async Task<IActionResult> AddUser()
        {
            var model = new UserModal();

            var roles = await _context.Roles.AsNoTracking().ToListAsync();
            foreach (var item in roles)
            {
                model.UserRoles.Add(new SelectListItem { Text = item.Name, Value = item.Id });
            }

            return View(model);
        }

        [HttpPost]
        [AdminOnly]
        public async Task<IActionResult> AddUser(UserModal model)
        {
            ModelState.Remove("Id");

            if (!ModelState.IsValid)
            {
                model.UserRoles = await GetUserRoles();
                return View(model);
            }

            var existingUser = await _userManager.FindByEmailAsync(model.Email);
            if (existingUser != null)
            {
                ModelState.AddModelError("Email", "Email address is already in use");
                model.UserRoles = await GetUserRoles();
                return View(model);
            }

            var existingUserName = await _userManager.FindByNameAsync(model.NormalizedUserName);
            if (existingUserName != null)
            {
                ModelState.AddModelError("NormalizedUserName", "User Name already exists");
                model.UserRoles = await GetUserRoles();
                return View(model);
            }

            var user = new ApplicationUser
            {
                FullName = model.UserName,
                UserName = model.NormalizedUserName,
                Email = model.Email,
                EmailConfirmed = true,
                PhoneNumber = model.PhoneNumber?.Trim() ?? "",
                TwoFactorEnabled = false,
                LockoutEnabled = true,
                IsDeleted = false
            };

            var result = await _userManager.CreateAsync(user, model.PasswordHash);

            if (!result.Succeeded)
            {
                foreach (var error in result.Errors)
                {
                    ModelState.AddModelError(string.Empty, error.Description);
                }

                model.UserRoles = await GetUserRoles();
                return View(model);
            }

            if (!string.IsNullOrEmpty(model.RoleId))
            {
                var role = await _context.Roles.FirstOrDefaultAsync(x => x.Id == model.RoleId);
                if (role != null)
                {
                    var roleResult = await _userManager.AddToRoleAsync(user, role.Name);

                    if (!roleResult.Succeeded)
                    {
                        foreach (var error in roleResult.Errors)
                        {
                            ModelState.AddModelError(string.Empty, $"Role assignment failed: {error.Description}");
                        }

                        model.UserRoles = await GetUserRoles();
                        return View(model);
                    }
                }
            }

            TempData["SuccessMessage"] = "User created successfully";
            return RedirectToAction("UserList");
        }

        [AdminOnly]
        [HttpGet]
        public async Task<IActionResult> EditUser(string id)
        {
            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == id && !u.IsDeleted);
            if (user == null) return NotFound();

            var userRole = await _context.UserRoles.FirstOrDefaultAsync(x => x.UserId == user.Id);

            var model = new UserModal
            {
                Id = user.Id,
                UserName = user.FullName,
                PhoneNumber = user.PhoneNumber,
                Email = user.Email,
                RoleId = userRole != null ? userRole.RoleId : ""
            };

            // ❌ Removed .Result (deadlock)
            model.UserRoles.AddRange(await GetUserRoles());

            return View(model);
        }

        [HttpPost]
        [AdminOnly]
        public async Task<IActionResult> EditUser(UserModal model)
        {
            if (!ModelState.IsValid)
            {
                model.UserRoles = await GetUserRoles();
                return View(model);
            }

            var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == model.Id && !u.IsDeleted);
            if (user == null) return NotFound();

            user.FullName = model.UserName;
            user.PhoneNumber = model.PhoneNumber;

            // ✅ Password update properly (NO .Result)
            if (!string.IsNullOrEmpty(model.PasswordHash))
            {
                var token = await _userManager.GeneratePasswordResetTokenAsync(user);
                var passwordResult = await _userManager.ResetPasswordAsync(user, token, model.PasswordHash);

                if (!passwordResult.Succeeded)
                {
                    foreach (var error in passwordResult.Errors)
                        ModelState.AddModelError("", error.Description);

                    model.UserRoles = await GetUserRoles();
                    return View(model);
                }
            }

            // Update role via UserManager and rotate SecurityStamp when role changes
            var currentRoles = await _userManager.GetRolesAsync(user);
            var targetRole = !string.IsNullOrWhiteSpace(model.RoleId)
                ? await _context.Roles.AsNoTracking().FirstOrDefaultAsync(x => x.Id == model.RoleId)
                : null;
            var targetRoleName = targetRole?.Name;

            var roleChanged = targetRoleName == null
                ? currentRoles.Count > 0
                : currentRoles.Count != 1 || !currentRoles.Contains(targetRoleName, StringComparer.OrdinalIgnoreCase);

            if (roleChanged)
            {
                if (currentRoles.Count > 0)
                {
                    var removeResult = await _userManager.RemoveFromRolesAsync(user, currentRoles);
                    if (!removeResult.Succeeded)
                    {
                        foreach (var error in removeResult.Errors)
                            ModelState.AddModelError("", error.Description);

                        model.UserRoles = await GetUserRoles();
                        return View(model);
                    }
                }

                if (!string.IsNullOrWhiteSpace(targetRoleName))
                {
                    var addResult = await _userManager.AddToRoleAsync(user, targetRoleName);
                    if (!addResult.Succeeded)
                    {
                        foreach (var error in addResult.Errors)
                            ModelState.AddModelError("", error.Description);

                        model.UserRoles = await GetUserRoles();
                        return View(model);
                    }
                }

                await _userManager.UpdateSecurityStampAsync(user);
            }
            else
            {
                await _userManager.UpdateAsync(user);
            }

            return RedirectToAction("UserList");
        }

        private async Task<List<SelectListItem>> GetUserRoles()
        {
            var roles = await _context.Roles.AsNoTracking().ToListAsync();

            return roles.Select(r => new SelectListItem
            {
                Value = r.Id,
                Text = r.Name
            }).ToList();
        }

        #endregion

        #region Group User Mapping

        [AdminOnly]
        [HttpGet]
        public async Task<IActionResult> UserListInGroup(int id)
        {
            try
            {
                var currentUserId = GetUserId();

                var groupUserList = await _context.GroupUserMapping
                    .AsNoTracking()
                    .Where(x => x.Active && x.GroupId == id)
                    .Select(x => x.UserId)
                    .ToListAsync();

                var userRoles = from role in _context.Roles
                                join userRole in _context.UserRoles on role.Id equals userRole.RoleId
                                select new
                                {
                                    UserId = userRole.UserId,
                                    RoleName = role.Name
                                };

                var userList = await _context.Users
                    .AsNoTracking()
                    .Where(u => !u.IsDeleted)
                    .Select(u => new UserViewModel
                    {
                        Id = u.Id,
                        UserName = u.FullName,
                        Email = u.Email,
                        RoleName = userRoles.Any() ? userRoles.FirstOrDefault(x => x.UserId == u.Id).RoleName : "",
                        IsCurrentUser = (currentUserId == u.Id),
                        PhoneNumber = u.PhoneNumber,
                        IsAlreadyInGroup = groupUserList.Contains(u.Id)
                    })
                    .ToListAsync();

                return Json(userList);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ UserListInGroup failed | GroupId={GroupId}", id);
                return Json(new { success = false, message = "Could not load users." });
            }
        }

        [HttpPost]
        [AdminOnly]
        public async Task<IActionResult> CreateUserGroupMapping([FromForm] string userId, [FromForm] int GroupId)
        {
            try
            {
                if (string.IsNullOrEmpty(userId) || GroupId <= 0)
                    return BadRequest(new { success = false, message = "Group And User is required." });

                var currentUserId = GetUserId();

                var userGroupMapping = await _context.GroupUserMapping
                    .FirstOrDefaultAsync(x => x.GroupId == GroupId && x.UserId == userId);

                if (userGroupMapping != null)
                {
                    userGroupMapping.Active = true;
                    userGroupMapping.AddedBy = currentUserId;
                    userGroupMapping.CreatedOn = DateTime.Now;

                    await _context.SaveChangesAsync();

                    await SyncUserAddedToGroupAsync(userId, GroupId);

                    return Ok(new { success = true, message = "User added in group successfully!" });
                }

                var groupUserMapping = new GroupUserMapping
                {
                    UserId = userId,
                    GroupId = GroupId,
                    Active = true,
                    AddedBy = currentUserId,
                    RemovedBy = "0",
                    CreatedOn = DateTime.Now
                };

                _context.GroupUserMapping.Add(groupUserMapping);
                await _context.SaveChangesAsync();

                await SyncUserAddedToGroupAsync(userId, GroupId);

                return Ok(new { success = true, message = "User added in group successfully!" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ CreateUserGroupMapping failed | UserId={UserId} | GroupId={GroupId}", userId, GroupId);
                return StatusCode(500, new { success = false, message = "Error updating group membership." });
            }
        }

        [HttpPost]
        [AdminOnly]
        public async Task<IActionResult> RemoveUserGroupMapping([FromForm] string userId, [FromForm] int GroupId)
        {
            try
            {
                if (string.IsNullOrEmpty(userId) || GroupId <= 0)
                    return BadRequest(new { success = false, message = "Group And User is required." });

                var currentUserId = GetUserId();

                var userGroupMapping = await _context.GroupUserMapping
                    .FirstOrDefaultAsync(x => x.GroupId == GroupId && x.UserId == userId);

                if (userGroupMapping != null)
                {
                    userGroupMapping.Active = false;
                    userGroupMapping.RemovedBy = currentUserId;

                    await _context.SaveChangesAsync();

                    // Remove this user's pin for the unassigned room
                    var groupIdText = GroupId.ToString();
                    await _context.UserPinnedChats
                        .Where(p => p.UserId == userId && p.IsRoom && p.TargetId == groupIdText)
                        .ExecuteDeleteAsync();

                    await SyncUserRemovedFromGroupAsync(userId, GroupId);

                    return Ok(new { success = true, message = "User removed from group successfully!" });
                }

                return BadRequest(new { success = false, message = "Something is wrong, please try again!" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "❌ RemoveUserGroupMapping failed | UserId={UserId} | GroupId={GroupId}", userId, GroupId);
                return StatusCode(500, new { success = false, message = "Error updating group membership." });
            }
        }

        #endregion

        private async Task RevokeLiveUserSessionAsync(string userId, string reason)
        {
            try
            {
                var connIds = BasicChatHub.GetConnectionsForUser(userId);
                foreach (var connId in connIds)
                {
                    var groups = BasicChatHub.GetTrackedGroupsForConnection(connId);
                    foreach (var group in groups)
                    {
                        await _hubContext.Groups.RemoveFromGroupAsync(connId, group);
                        BasicChatHub.RemoveConnectionFromTrackedGroup(connId, group);
                    }
                }

                await _hubContext.Clients.User(userId).SendAsync("SessionRevoked", reason);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live SignalR revocation notification failed | UserId={UserId}", userId);
            }
        }

        private async Task SyncUserAddedToGroupAsync(string userId, int groupId)
        {
            try
            {
                var roomName = await _context.ChatRoom
                    .AsNoTracking()
                    .Where(r => r.Id == groupId && !r.isDelete)
                    .Select(r => r.Name)
                    .FirstOrDefaultAsync();

                if (string.IsNullOrWhiteSpace(roomName))
                    return;

                foreach (var connId in BasicChatHub.GetConnectionsForUser(userId))
                {
                    await _hubContext.Groups.AddToGroupAsync(connId, roomName);
                    BasicChatHub.AddConnectionToTrackedGroup(connId, roomName);
                }

                await _hubContext.Clients.User(userId).SendAsync("RoomListUpdated");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live SignalR group add sync failed | UserId={UserId} | GroupId={GroupId}", userId, groupId);
            }
        }

        private async Task SyncUserRemovedFromGroupAsync(string userId, int groupId)
        {
            try
            {
                var roomName = await _context.ChatRoom
                    .AsNoTracking()
                    .Where(r => r.Id == groupId)
                    .Select(r => r.Name)
                    .FirstOrDefaultAsync();

                if (!string.IsNullOrWhiteSpace(roomName))
                {
                    foreach (var connId in BasicChatHub.GetConnectionsForUser(userId))
                    {
                        await _hubContext.Groups.RemoveFromGroupAsync(connId, roomName);
                        BasicChatHub.RemoveConnectionFromTrackedGroup(connId, roomName);
                    }

                    await _hubContext.Clients.User(userId).SendAsync("RemovedFromRoom", roomName);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live SignalR group remove sync failed | UserId={UserId} | GroupId={GroupId}", userId, groupId);
            }
        }

        private async Task MigrateLiveGroupRenameAsync(int groupId, string oldName, string newName)
        {
            try
            {
                var connIds = new HashSet<string>(BasicChatHub.GetConnectionsInGroup(oldName), StringComparer.Ordinal);
                var memberUserIds = await _context.GroupUserMapping
                    .AsNoTracking()
                    .Where(g => g.GroupId == groupId && g.Active)
                    .Select(g => g.UserId)
                    .ToListAsync();

                foreach (var memberId in memberUserIds)
                {
                    foreach (var connId in BasicChatHub.GetConnectionsForUser(memberId))
                        connIds.Add(connId);
                }

                foreach (var connId in connIds)
                {
                    await _hubContext.Groups.RemoveFromGroupAsync(connId, oldName);
                    BasicChatHub.RemoveConnectionFromTrackedGroup(connId, oldName);
                    await _hubContext.Groups.AddToGroupAsync(connId, newName);
                    BasicChatHub.AddConnectionToTrackedGroup(connId, newName);
                }

                await _hubContext.Clients.Group(newName).SendAsync("RoomRenamed", oldName, newName);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live SignalR group rename sync failed | OldName={OldName} | NewName={NewName}", oldName, newName);
            }
        }

        private async Task RevokeLiveGroupAsync(string roomName)
        {
            try
            {
                await _hubContext.Clients.Group(roomName).SendAsync("RoomDeleted", roomName);

                var connIds = BasicChatHub.GetConnectionsInGroup(roomName);
                foreach (var connId in connIds)
                {
                    await _hubContext.Groups.RemoveFromGroupAsync(connId, roomName);
                    BasicChatHub.RemoveConnectionFromTrackedGroup(connId, roomName);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live SignalR group delete sync failed | Room={RoomName}", roomName);
            }
        }

        private string GetUserId()
        {
            return HttpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        }
    }
}
