using Elocaro.Application.Common;
using Microsoft.AspNetCore.Identity;

namespace Elocaro.Infrastructure.Accounts;

/// <summary>
/// Accounts of the administration. Only the user management may change or remove them, because it checks who is acting; whoever maintains
/// people could otherwise remove an administrator by linking a person to that account.
/// </summary>
internal static class StaffAccounts
{
    public static async Task<bool> IsStaffAsync(UserManager<ApplicationUser> userManager, ApplicationUser account) =>
        await userManager.IsInRoleAsync(account, Roles.Admin) || await userManager.IsInRoleAsync(account, Roles.Manager);
}
