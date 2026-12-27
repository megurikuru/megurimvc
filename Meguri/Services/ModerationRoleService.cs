using System;
using System.Linq;
using System.Threading.Tasks;
using Meguri.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meguri.Services {
    public class ModerationConf {
        public const string AdminRoleName = "Admin";

        public string[] AdminUserNames { get; set; } = [];
    }

    public interface IModerationRoleService {
        Task EnsureAdminRolesOnStartupAsync();
        Task EnsureAdminRoleIfConfiguredAsync(ApplicationUser user);
    }

    public class ModerationRoleService : IModerationRoleService {
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly RoleManager<IdentityRole> _roleManager;
        private readonly ModerationConf _options;
        private readonly ILogger<ModerationRoleService> _logger;

        public ModerationRoleService(
            UserManager<ApplicationUser> userManager,
            RoleManager<IdentityRole> roleManager,
            IOptions<ModerationConf> options,
            ILogger<ModerationRoleService>? logger = null) {
            _userManager = userManager;
            _roleManager = roleManager;
            _options = options.Value ?? new ModerationConf();
            _logger = logger ?? NullLogger<ModerationRoleService>.Instance;
        }

        public async Task EnsureAdminRolesOnStartupAsync() {
            await EnsureAdminRoleExistsAsync();

            var configuredNames = GetConfiguredAdminUserNames();
            if (configuredNames.Length == 0) {
                return;
            }

            foreach (var adminUserName in configuredNames) {
                var user = await _userManager.FindByNameAsync(adminUserName);
                if (user == null || user.IsWithdrawn || user.IsSuspended) {
                    continue;
                }

                if (!await _userManager.IsInRoleAsync(user, ModerationConf.AdminRoleName)) {
                    var result = await _userManager.AddToRoleAsync(user, ModerationConf.AdminRoleName);
                    if (result.Succeeded) {
                        _logger.LogInformation("Assigned Admin role to configured user '{UserName}'.", user.UserName);
                    } else {
                        _logger.LogWarning("Failed to assign Admin role to '{UserName}': {Errors}",
                            user.UserName,
                            string.Join(", ", result.Errors.Select(e => e.Description)));
                    }
                }
            }
        }

        public async Task EnsureAdminRoleIfConfiguredAsync(ApplicationUser user) {
            if (user == null || string.IsNullOrWhiteSpace(user.UserName) || user.IsWithdrawn || user.IsSuspended) {
                return;
            }

            var configuredNames = GetConfiguredAdminUserNames();
            if (!configuredNames.Any(name => string.Equals(name, user.UserName.Trim(), StringComparison.OrdinalIgnoreCase))) {
                return;
            }

            await EnsureAdminRoleExistsAsync();
            if (!await _userManager.IsInRoleAsync(user, ModerationConf.AdminRoleName)) {
                var result = await _userManager.AddToRoleAsync(user, ModerationConf.AdminRoleName);
                if (result.Succeeded) {
                    _logger.LogInformation("Assigned Admin role to newly provisioned user '{UserName}'.", user.UserName);
                }
            }
        }

        private async Task EnsureAdminRoleExistsAsync() {
            if (!await _roleManager.RoleExistsAsync(ModerationConf.AdminRoleName)) {
                await _roleManager.CreateAsync(new IdentityRole(ModerationConf.AdminRoleName));
            }
        }

        private string[] GetConfiguredAdminUserNames() {
            if (_options.AdminUserNames == null || _options.AdminUserNames.Length == 0) {
                return [];
            }

            return _options.AdminUserNames
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }
}
