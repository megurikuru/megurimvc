using System;
using System.Collections.Generic;
using System.Linq;
using System.Buffers.Text;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;
using Meguri.Data;
using Meguri.Extensions;
using Meguri.Models;
using Meguri.ViewModels.Manage;
using Meguri.ViewModels.Shared;
using Meguri.Services;
using Meguri.Validation;

namespace Meguri.Controllers {
    [Authorize]
    [Route("[controller]/[action]")]
    public class ManageController : Controller {
        private const int NotificationsPageSize = 30;

        private readonly UserManager<ApplicationUser> _userManager;
        private readonly SignInManager<ApplicationUser> _signInManager;
        private readonly IAppEmailSender _emailSender;
        private readonly ILogger _logger;
        private readonly UrlEncoder _urlEncoder;
        private readonly IStringLocalizer<SharedResource> _localizer;
        private readonly ApplicationDbContext _context;
        private readonly IR2StorageService _r2StorageService;
        private readonly IImageProcessingService _imageProcessingService;
        private readonly BackupConf _backupConf;
        private readonly IMarkdownService _markdownService;
        private readonly INotificationService _notificationService;
        private readonly IAuditLogger _auditLogger;

        private const string AuthenticatorUriFormat = "otpauth://totp/{0}:{1}?secret={2}&issuer={0}&digits=6";
        private const string RecoveryCodesKey = nameof(RecoveryCodesKey);

        public ManageController(
          UserManager<ApplicationUser> userManager,
          SignInManager<ApplicationUser> signInManager,
          IAppEmailSender emailSender,
          ILogger<ManageController> logger,
          UrlEncoder urlEncoder,
          IStringLocalizer<SharedResource> localizer,
          ApplicationDbContext context,
          IR2StorageService r2StorageService,
          IImageProcessingService imageProcessingService,
          IOptions<BackupConf>? backupOptions = null,
          IMarkdownService? markdownService = null,
          INotificationService? notificationService = null,
          IAuditLogger? auditLogger = null) {
            _imageProcessingService = imageProcessingService;
            _context = context;
            _r2StorageService = r2StorageService;
            _userManager = userManager;
            _signInManager = signInManager;
            _emailSender = emailSender;
            _logger = logger;
            _urlEncoder = urlEncoder;
            _localizer = localizer;
            _backupConf = backupOptions?.Value ?? new BackupConf();
            _markdownService = markdownService ?? new MarkdownService();
            _notificationService = notificationService ?? new NotificationService(context);
            _auditLogger = auditLogger ?? NullAuditLogger.Instance;
        }

        [TempData]
        public string StatusMessage { get; set; }

        // 存在しないユーザーの認証Cookieが残っている場合は、サインアウトしてログイン画面へ戻す
        private async Task<IActionResult> SignOutAndRedirectToLoginAsync() {
            await _signInManager.SignOutAsync();
            return RedirectToAction(nameof(AccountController.Login), "Account");
        }

        [HttpGet]
        public async Task<IActionResult> Passkeys() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }
            var passkeys = await _userManager.GetPasskeysAsync(user);
            var model = new PasskeysViewModel {
                StatusMessage = StatusMessage,
                Passkeys = passkeys.Select(p => new PasskeyItem {
                    Id = Base64Url.EncodeToString(p.CredentialId),
                    Name = p.Name,
                    CreatedAt = p.CreatedAt
                }).ToList(),
                HasPassword = await _userManager.HasPasswordAsync(user),
                Is2faEnabled = user.TwoFactorEnabled,
                HasAuthenticator = await _userManager.GetAuthenticatorKeyAsync(user) != null
            };
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> PasskeyCreationOptions() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return Unauthorized();
            }
            var userId = await _userManager.GetUserIdAsync(user);
            var userName = await _userManager.GetUserNameAsync(user) ?? _localizer["Common_UnknownUser"].Value;
            var optionsJson = await _signInManager.MakePasskeyCreationOptionsAsync(new PasskeyUserEntity {
                Id = userId,
                Name = userName,
                DisplayName = userName
            });
            return Content(optionsJson, "application/json");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> AddPasskey(string credentialJson, string name) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }
            if (string.IsNullOrEmpty(credentialJson)) {
                StatusMessage = _localizer["Manage_Passkeys_Failed"].Value;
                return RedirectToAction(nameof(Passkeys));
            }
            var attestation = await _signInManager.PerformPasskeyAttestationAsync(credentialJson);
            if (!attestation.Succeeded) {
                _logger.LogWarning("Passkey registration failed: {Error}", attestation.Failure?.Message);
                StatusMessage = _localizer["Manage_Passkeys_Failed"].Value;
                return RedirectToAction(nameof(Passkeys));
            }
            attestation.Passkey.Name = string.IsNullOrWhiteSpace(name) ? _localizer["Manage_Passkeys_DefaultName"].Value : name.Trim();
            var result = await _userManager.AddOrUpdatePasskeyAsync(user, attestation.Passkey);
            if (result.Succeeded) {
                _auditLogger.LogAccountLifecycle(HttpContext, "PasskeyAdded", user.Id, "User", user.Id);
            }
            StatusMessage = result.Succeeded ? _localizer["Manage_Passkeys_Added"].Value : _localizer["Manage_Passkeys_Failed"].Value;
            return RedirectToAction(nameof(Passkeys));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RemovePasskey(string id) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }
            var passkeys = await _userManager.GetPasskeysAsync(user);
            var hasPassword = await _userManager.HasPasswordAsync(user);
            if (!hasPassword && passkeys.Count <= 1) {
                StatusMessage = _localizer["Manage_Passkeys_CannotRemoveLastAuthMethod"].Value;
                return RedirectToAction(nameof(Passkeys));
            }
            var result = await _userManager.RemovePasskeyAsync(user, Base64Url.DecodeFromChars(id));
            if (result.Succeeded) {
                _auditLogger.LogAccountLifecycle(HttpContext, "PasskeyRemoved", user.Id, "User", user.Id);
            }
            StatusMessage = result.Succeeded ? _localizer["Manage_Passkeys_Removed"].Value : _localizer["Manage_Passkeys_Failed"].Value;
            return RedirectToAction(nameof(Passkeys));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RemovePasswordAndTwoFactor() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var passkeys = await _userManager.GetPasskeysAsync(user);
            if (passkeys.Count == 0 || !await _userManager.HasPasswordAsync(user)) {
                StatusMessage = _localizer["Manage_Passkeys_Failed"].Value;
                return RedirectToAction(nameof(Passkeys));
            }

            var removePasswordResult = await _userManager.RemovePasswordAsync(user);
            if (!removePasswordResult.Succeeded) {
                AddErrors(removePasswordResult);
                return RedirectToAction(nameof(Passkeys));
            }

            if (user.TwoFactorEnabled) {
                var disable2faResult = await _userManager.SetTwoFactorEnabledAsync(user, false);
                if (!disable2faResult.Succeeded) {
                    _logger.LogWarning("Failed to disable 2FA for user {UserId}", user.Id);
                }
            }
            await _userManager.ResetAuthenticatorKeyAsync(user);

            await _signInManager.RefreshSignInAsync(user);
            _logger.LogInformation("User with ID {UserId} removed password and 2FA.", user.Id);
            _auditLogger.LogAccountLifecycle(HttpContext, "PasswordAnd2faRemoved", user.Id, "User", user.Id);
            StatusMessage = _localizer["Manage_Passkeys_PasswordAnd2faRemoved"].Value;
            return RedirectToAction(nameof(Passkeys));
        }

        [HttpGet]
        public async Task<IActionResult> Index() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var urls = user.ExternalUrls.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(5).Cast<string?>().ToList();
            while (urls.Count < 5) urls.Add(null);

            var model = new IndexViewModel {
                Username = user.UserName,
                Email = user.Email,
                PhoneNumber = user.PhoneNumber,
                DateOfBirth = user.DateOfBirth,
                Bio = user.Bio,
                UseMarkdownBio = user.UseMarkdownBio,
                IsEmailConfirmed = user.EmailConfirmed,
                IsProfilePublic = user.IsProfilePublic,
                AvatarImageId = user.ActiveAvatarImageId,
                HeaderImageId = user.HeaderImageId,
                ExternalUrls = urls,
                StatusMessage = StatusMessage
            };

            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequestSizeLimit(20L * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 20L * 1024 * 1024)]
        public async Task<IActionResult> Index(IndexViewModel model) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            model.AvatarImageId = user.ActiveAvatarImageId;
            model.HeaderImageId = user.HeaderImageId;
            model.IsEmailConfirmed = user.EmailConfirmed;
            model.DateOfBirth = user.DateOfBirth;

            if (model.Username != user.UserName && !UserNamePolicy.IsValid(model.Username)) {
                ModelState.AddModelError(nameof(model.Username), _localizer["Validation_UserNamePolicy"]);
            }

            var newEmail = model.Email?.Trim();
            bool isEmailChangeRequested = !string.IsNullOrEmpty(newEmail)
                && !string.Equals(newEmail, user.Email, StringComparison.OrdinalIgnoreCase);
            if (isEmailChangeRequested) {
                var normalizedNewEmail = _userManager.NormalizeEmail(newEmail);
                var emailInUse = await _userManager.Users
                    .AnyAsync(u => u.Id != user.Id && u.NormalizedEmail == normalizedNewEmail);
                if (emailInUse) {
                    ModelState.AddModelError(nameof(model.Email), _localizer["Manage_Error_EmailAlreadyInUse"]);
                }
            }

            var urls = (model.ExternalUrls ?? new List<string?>())
                .Select(u => u?.Trim())
                .Where(u => !string.IsNullOrEmpty(u))
                .Cast<string>()
                .ToList();
            if (urls.Count > 5) {
                ModelState.AddModelError(nameof(model.ExternalUrls), _localizer["Manage_Error_MaxUrls"]);
            }
            foreach (var u in urls) {
                if (u.Length > 500 || !Uri.TryCreate(u, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) {
                    ModelState.AddModelError(nameof(model.ExternalUrls), string.Format(_localizer["Manage_Error_InvalidUrl"].Value, u));
                }
            }
            if (model.AvatarFile != null && model.AvatarFile.Length > ImageProcessingService.MaxInputSizeBytes) {
                ModelState.AddModelError(nameof(model.AvatarFile), $"{model.AvatarFile.FileName}: {string.Format(_localizer["Image_Error_MaxSizeExceeded"].Value, model.AvatarFile.Length / 1024.0 / 1024.0)}");
            }
            if (model.HeaderFile != null && model.HeaderFile.Length > ImageProcessingService.MaxInputSizeBytes) {
                ModelState.AddModelError(nameof(model.HeaderFile), $"{model.HeaderFile.FileName}: {string.Format(_localizer["Image_Error_MaxSizeExceeded"].Value, model.HeaderFile.Length / 1024.0 / 1024.0)}");
            }
            if (!ModelState.IsValid) {
                model.ExternalUrls ??= new List<string?>();
                while (model.ExternalUrls.Count < 5) model.ExternalUrls.Add(null);
                return View(model);
            }

            bool isChanged = false;
            bool isUsernameChanged = false;
            var username = user.UserName;
            if (model.Username != username) {
                isChanged = true;
                var setUserNameResult = await _userManager.SetUserNameAsync(user, model.Username);
                if (!setUserNameResult.Succeeded) {
                    foreach (var error in setUserNameResult.Errors) {
                        ModelState.AddModelError(nameof(model.Username), error.Description);
                    }
                    model.ExternalUrls ??= new List<string?>();
                    while (model.ExternalUrls.Count < 5) model.ExternalUrls.Add(null);
                    return View(model);
                }
                isUsernameChanged = true;
            }

            var phoneNumber = user.PhoneNumber;
            if (model.PhoneNumber != phoneNumber) {
                isChanged = true;
                var setPhoneResult = await _userManager.SetPhoneNumberAsync(user, model.PhoneNumber);
                if (!setPhoneResult.Succeeded) {
                    throw new ApplicationException($"Unexpected error occurred setting phone number for user with ID '{user.Id}'.");
                }
            }

            bool isUserModified = false;
            if ((model.Bio ?? string.Empty) != user.Bio) {
                user.Bio = model.Bio ?? string.Empty;
                isUserModified = true;
                isChanged = true;
            }

            if (user.UseMarkdownBio != model.UseMarkdownBio) {
                user.UseMarkdownBio = model.UseMarkdownBio;
                isUserModified = true;
                isChanged = true;
            }

            if (user.IsProfilePublic != model.IsProfilePublic) {
                user.IsProfilePublic = model.IsProfilePublic;
                isUserModified = true;
                isChanged = true;
            }

            var joinedUrls = string.Join('\n', urls);
            if (user.ExternalUrls != joinedUrls) {
                user.ExternalUrls = joinedUrls;
                isUserModified = true;
                isChanged = true;
            }

            try {
                if (model.RemoveAvatar && user.ActiveAvatarImageId != null) { user.ActiveAvatarImageId = null; isUserModified = isChanged = true; }
                if (model.RemoveHeader && user.HeaderImageId != null) { user.HeaderImageId = null; isUserModified = isChanged = true; }
                if (model.AvatarFile != null && model.AvatarFile.Length > 0) {
                    user.ActiveAvatarImageId = (await SaveProfileImageAsync(user, model.AvatarFile)).Id;
                    isUserModified = isChanged = true;
                }
                if (model.HeaderFile != null && model.HeaderFile.Length > 0) {
                    user.HeaderImageId = (await SaveProfileImageAsync(user, model.HeaderFile)).Id;
                    isUserModified = isChanged = true;
                }
            } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
                ModelState.AddModelError(string.Empty, ex.Message);
                while (model.ExternalUrls.Count < 5) model.ExternalUrls.Add(null);
                return View(model);
            } catch (Exception ex) {
                _logger.LogError(ex, "Failed to save profile image for user {UserId}.", user.Id);
                ModelState.AddModelError(string.Empty, _localizer["Image_Error_UploadFailed"].Value);
                while (model.ExternalUrls.Count < 5) model.ExternalUrls.Add(null);
                return View(model);
            }

            if (isUserModified) {
                var updateResult = await _userManager.UpdateAsync(user);
                if (!updateResult.Succeeded) {
                    throw new ApplicationException($"Unexpected error occurred updating profile for user with ID '{user.Id}'.");
                }
            }

            if (isUsernameChanged) {
                _auditLogger.LogAccountLifecycle(HttpContext, "UserNameChanged", user.Id, "User", user.Id);
            }

            if (isEmailChangeRequested) {
                var code = await _userManager.GenerateChangeEmailTokenAsync(user, newEmail!);
                var callbackUrl = Url.EmailChangeConfirmationLink(user.Id, newEmail!, code, Request.Scheme);
                await _emailSender.SendEmailChangeConfirmationLinkAsync(user, newEmail!, callbackUrl);
                _auditLogger.LogAccountLifecycle(HttpContext, "EmailChangeRequested", user.Id, "User", user.Id);
            }

            if (isEmailChangeRequested && isChanged) {
                StatusMessage = _localizer["Manage_Profile_UpdatedAndEmailChangeSent"];
            } else if (isEmailChangeRequested) {
                StatusMessage = _localizer["Manage_EmailChangeConfirmationSent"];
            } else {
                StatusMessage = isChanged ? _localizer["Manage_Profile_Updated"] : _localizer["Manage_Profile_NoChanges"];
            }
            return RedirectToAction(nameof(Index));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SendVerificationEmail() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var code = await _userManager.GenerateEmailConfirmationTokenAsync(user);
            var callbackUrl = Url.EmailConfirmationLink(user.Id, code, Request.Scheme);
            var email = user.Email;
            await _emailSender.SendConfirmationLinkAsync(user, email, callbackUrl);

            StatusMessage = _localizer["Manage_VerificationEmailSent"].Value;
            return RedirectToAction(nameof(Index));
        }

        [HttpGet]
        public async Task<IActionResult> ChangePassword() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var hasPassword = await _userManager.HasPasswordAsync(user);
            if (!hasPassword) {
                return RedirectToAction(nameof(SetPassword));
            }

            var passkeys = await _userManager.GetPasskeysAsync(user);
            var model = new ChangePasswordViewModel {
                StatusMessage = StatusMessage,
                CanRemovePasswordAnd2fa = passkeys.Count > 0
            };
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var passkeys = await _userManager.GetPasskeysAsync(user);
            model.CanRemovePasswordAnd2fa = passkeys.Count > 0;

            if (!ModelState.IsValid) {
                return View(model);
            }

            var changePasswordResult = await _userManager.ChangePasswordAsync(user, model.OldPassword, model.NewPassword);
            if (!changePasswordResult.Succeeded) {
                AddErrors(changePasswordResult);
                return View(model);
            }

            await _signInManager.SignInAsync(user, isPersistent: false);
            _logger.LogInformation("User changed their password successfully.");
            _auditLogger.LogAccountLifecycle(HttpContext, "PasswordChanged", user.Id, "User", user.Id);
            StatusMessage = _localizer["Manage_PasswordChanged"].Value;

            return RedirectToAction(nameof(ChangePassword));
        }

        [HttpGet]
        public async Task<IActionResult> SetPassword() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var hasPassword = await _userManager.HasPasswordAsync(user);

            if (hasPassword) {
                return RedirectToAction(nameof(ChangePassword));
            }

            var passkeys = await _userManager.GetPasskeysAsync(user);
            var model = new SetPasswordViewModel {
                StatusMessage = StatusMessage,
                HasPasskeys = passkeys.Count > 0
            };
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SetPassword(SetPasswordViewModel model) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var passkeys = await _userManager.GetPasskeysAsync(user);
            model.HasPasskeys = passkeys.Count > 0;
            if (model.HasPasskeys) {
                return RedirectToAction(nameof(SetPassword));
            }

            if (!ModelState.IsValid) {
                return View(model);
            }

            var addPasswordResult = await _userManager.AddPasswordAsync(user, model.NewPassword);
            if (!addPasswordResult.Succeeded) {
                AddErrors(addPasswordResult);
                return View(model);
            }

            await _signInManager.SignInAsync(user, isPersistent: false);
            _auditLogger.LogAccountLifecycle(HttpContext, "PasswordSet", user.Id, "User", user.Id);
            StatusMessage = _localizer["Manage_PasswordSet"].Value;

            return RedirectToAction(nameof(SetPassword));
        }

        [NonAction]
        [HttpGet]
        public async Task<IActionResult> ExternalLogins() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var model = new ExternalLoginsViewModel { CurrentLogins = await _userManager.GetLoginsAsync(user) };
            model.OtherLogins = (await _signInManager.GetExternalAuthenticationSchemesAsync())
                .Where(auth => model.CurrentLogins.All(ul => auth.Name != ul.LoginProvider))
                .ToList();
            model.ShowRemoveButton = await _userManager.HasPasswordAsync(user) || model.CurrentLogins.Count > 1;
            model.StatusMessage = StatusMessage;

            return View(model);
        }

        [NonAction]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> LinkLogin(string provider) {
            // Clear the existing external cookie to ensure a clean login process
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

            // Request a redirect to the external login provider to link a login for the current user
            var redirectUrl = Url.Action(nameof(LinkLoginCallback));
            var properties = _signInManager.ConfigureExternalAuthenticationProperties(provider, redirectUrl, _userManager.GetUserId(User));
            return new ChallengeResult(provider, properties);
        }

        [NonAction]
        [HttpGet]
        public async Task<IActionResult> LinkLoginCallback() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var info = await _signInManager.GetExternalLoginInfoAsync(user.Id);
            if (info == null) {
                throw new ApplicationException($"Unexpected error occurred loading external login info for user with ID '{user.Id}'.");
            }

            var result = await _userManager.AddLoginAsync(user, info);
            if (!result.Succeeded) {
                throw new ApplicationException($"Unexpected error occurred adding external login for user with ID '{user.Id}'.");
            }

            // Clear the existing external cookie to ensure a clean login process
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

            StatusMessage = _localizer["Manage_ExternalLoginAdded"].Value;
            return RedirectToAction(nameof(ExternalLogins));
        }

        [NonAction]
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RemoveLogin(RemoveLoginViewModel model) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var result = await _userManager.RemoveLoginAsync(user, model.LoginProvider, model.ProviderKey);
            if (!result.Succeeded) {
                throw new ApplicationException($"Unexpected error occurred removing external login for user with ID '{user.Id}'.");
            }

            await _signInManager.SignInAsync(user, isPersistent: false);
            StatusMessage = _localizer["Manage_ExternalLoginRemoved"].Value;
            return RedirectToAction(nameof(ExternalLogins));
        }

        [HttpGet]
        public async Task<IActionResult> TwoFactorAuthentication() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var model = new TwoFactorAuthenticationViewModel {
                HasAuthenticator = await _userManager.GetAuthenticatorKeyAsync(user) != null,
                Is2faEnabled = user.TwoFactorEnabled,
                RecoveryCodesLeft = await _userManager.CountRecoveryCodesAsync(user),
            };

            return View(model);
        }

        [HttpGet]
        public async Task<IActionResult> Disable2faWarning() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            if (!user.TwoFactorEnabled) {
                throw new ApplicationException($"Unexpected error occured disabling 2FA for user with ID '{user.Id}'.");
            }

            return View(nameof(Disable2fa));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Disable2fa() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var disable2faResult = await _userManager.SetTwoFactorEnabledAsync(user, false);
            if (!disable2faResult.Succeeded) {
                throw new ApplicationException($"Unexpected error occured disabling 2FA for user with ID '{user.Id}'.");
            }

            _logger.LogInformation("User with ID {UserId} has disabled 2fa.", user.Id);
            _auditLogger.LogAccountLifecycle(HttpContext, "TwoFactorDisabled", user.Id, "User", user.Id);
            return RedirectToAction(nameof(TwoFactorAuthentication));
        }

        [HttpGet]
        public async Task<IActionResult> EnableAuthenticator() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var model = new EnableAuthenticatorViewModel();
            await LoadSharedKeyAndQrCodeUriAsync(user, model);

            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EnableAuthenticator(EnableAuthenticatorViewModel model) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            if (!ModelState.IsValid) {
                await LoadSharedKeyAndQrCodeUriAsync(user, model);
                return View(model);
            }

            // Strip spaces and hypens
            var verificationCode = model.Code.Replace(" ", string.Empty).Replace("-", string.Empty);

            var is2faTokenValid = await _userManager.VerifyTwoFactorTokenAsync(
                user, _userManager.Options.Tokens.AuthenticatorTokenProvider, verificationCode);

            if (!is2faTokenValid) {
                ModelState.AddModelError("Code", _localizer["Manage_Error_InvalidVerificationCode"]);
                await LoadSharedKeyAndQrCodeUriAsync(user, model);
                return View(model);
            }

            await _userManager.SetTwoFactorEnabledAsync(user, true);
            _logger.LogInformation("User with ID {UserId} has enabled 2FA with an authenticator app.", user.Id);
            _auditLogger.LogAccountLifecycle(HttpContext, "TwoFactorEnabled", user.Id, "User", user.Id);
            var recoveryCodes = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);
            TempData[RecoveryCodesKey] = recoveryCodes.ToArray();

            return RedirectToAction(nameof(ShowRecoveryCodes));
        }

        [HttpGet]
        public IActionResult ShowRecoveryCodes() {
            var recoveryCodes = (string[])TempData[RecoveryCodesKey];
            if (recoveryCodes == null) {
                return RedirectToAction(nameof(TwoFactorAuthentication));
            }

            var model = new ShowRecoveryCodesViewModel { RecoveryCodes = recoveryCodes };
            return View(model);
        }

        [HttpGet]
        public IActionResult ResetAuthenticatorWarning() {
            return View(nameof(ResetAuthenticator));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetAuthenticator() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            await _userManager.SetTwoFactorEnabledAsync(user, false);
            await _userManager.ResetAuthenticatorKeyAsync(user);
            _logger.LogInformation("User with id '{UserId}' has reset their authentication app key.", user.Id);
            _auditLogger.LogAccountLifecycle(HttpContext, "AuthenticatorReset", user.Id, "User", user.Id);

            return RedirectToAction(nameof(EnableAuthenticator));
        }

        [HttpGet]
        public async Task<IActionResult> GenerateRecoveryCodesWarning() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            if (!user.TwoFactorEnabled) {
                throw new ApplicationException($"Cannot generate recovery codes for user with ID '{user.Id}' because they do not have 2FA enabled.");
            }

            return View(nameof(GenerateRecoveryCodes));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> GenerateRecoveryCodes() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            if (!user.TwoFactorEnabled) {
                throw new ApplicationException($"Cannot generate recovery codes for user with ID '{user.Id}' as they do not have 2FA enabled.");
            }

            var recoveryCodes = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 10);
            _logger.LogInformation("User with ID {UserId} has generated new 2FA recovery codes.", user.Id);
            _auditLogger.LogAccountLifecycle(HttpContext, "RecoveryCodesGenerated", user.Id, "User", user.Id);

            var model = new ShowRecoveryCodesViewModel { RecoveryCodes = recoveryCodes.ToArray() };

            return View(nameof(ShowRecoveryCodes), model);
        }

        [HttpGet]
        public async Task<IActionResult> Options() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var currentCulture = HttpContext.Features.Get<IRequestCultureFeature>()?.RequestCulture.UICulture.Name ?? "ja";
            if (!currentCulture.StartsWith("en", StringComparison.OrdinalIgnoreCase)) {
                currentCulture = "ja";
            } else {
                currentCulture = "en";
            }

            var rawColorMode = Request.Cookies["meguri_theme"];
            var colorMode = NormalizeColorMode(rawColorMode) ?? "auto";
            var isAdult = user.IsAdult();

            var model = new OptionsViewModel {
                Culture = currentCulture,
                ColorMode = colorMode,
                IsAdult = isAdult,
                ShowSexual = isAdult && user.ShowSexual,
                ShowViolence = isAdult && user.ShowViolence,
                NotifyMessages = user.NotifyMessages,
                NotifyReplies = user.NotifyReplies,
                NotifyReactions = user.NotifyReactions,
                StatusMessage = StatusMessage
            };

            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Options(OptionsViewModel model) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var normalizedCulture = NormalizeCulture(model.Culture);
            if (normalizedCulture != null) {
                Response.Cookies.Append(
                    CookieRequestCultureProvider.DefaultCookieName,
                    CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(normalizedCulture)),
                    new CookieOptions {
                        Expires = DateTimeOffset.UtcNow.AddYears(1),
                        IsEssential = true,
                        HttpOnly = true,
                        Secure = Request.IsHttps,
                        SameSite = SameSiteMode.Lax
                    }
                );
            }

            var normalizedColorMode = NormalizeColorMode(model.ColorMode);
            if (normalizedColorMode != null) {
                Response.Cookies.Append(
                    "meguri_theme",
                    normalizedColorMode,
                    new CookieOptions {
                        Expires = DateTimeOffset.UtcNow.AddYears(1),
                        IsEssential = true,
                        HttpOnly = true,
                        Secure = Request.IsHttps,
                        SameSite = SameSiteMode.Lax
                    }
                );
            }

            var isAdult = user.IsAdult();
            var newShowSexual = isAdult && model.ShowSexual;
            var newShowViolence = isAdult && model.ShowViolence;
            if (user.ShowSexual != newShowSexual
                || user.ShowViolence != newShowViolence
                || user.NotifyMessages != model.NotifyMessages
                || user.NotifyReplies != model.NotifyReplies
                || user.NotifyReactions != model.NotifyReactions) {
                user.ShowSexual = newShowSexual;
                user.ShowViolence = newShowViolence;
                user.NotifyMessages = model.NotifyMessages;
                user.NotifyReplies = model.NotifyReplies;
                user.NotifyReactions = model.NotifyReactions;
                var updateResult = await _userManager.UpdateAsync(user);
                if (!updateResult.Succeeded) {
                    AddErrors(updateResult);
                    model.IsAdult = isAdult;
                    return View(model);
                }
            }

            StatusMessage = _localizer["Manage_Options_Updated"];
            return RedirectToAction(nameof(Options));
        }

        [HttpGet]
        public async Task<IActionResult> Notifications(bool unreadOnly = false, int? skip = null) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            await _notificationService.PruneOldNotificationsAsync(user.Id);

            var unreadCount = await _context.Notifications
                .AsNoTracking()
                .CountAsync(n => n.RecipientUserId == user.Id && !n.IsRead);

            IQueryable<Notification> baseQuery = _context.Notifications
                .AsNoTracking()
                .Where(n => n.RecipientUserId == user.Id);

            if (unreadOnly) {
                baseQuery = baseQuery.Where(n => !n.IsRead);
            }

            var totalCount = await baseQuery.CountAsync();
            var resolvedSkip = Math.Max(0, skip ?? 0);
            if (totalCount > 0 && resolvedSkip >= totalCount) {
                resolvedSkip = ((totalCount - 1) / NotificationsPageSize) * NotificationsPageSize;
            }

            var entities = await baseQuery
                .OrderByDescending(n => n.CreatedAt)
                .ThenByDescending(n => n.Id)
                .Skip(resolvedSkip)
                .Take(NotificationsPageSize)
                .Include(n => n.ActorUser)
                .Include(n => n.Post)
                .Include(n => n.Comment)
                    .ThenInclude(c => c!.CommentImages)
                .Include(n => n.Conversation)
                .Include(n => n.Message)
                    .ThenInclude(m => m!.MessageImages)
                .ToListAsync();

            var isAdult = user.IsAdult();
            var isAdmin = User.IsInRole("Admin");

            var items = entities.Select(n => BuildNotificationItemViewModel(n, user, isAdult, isAdmin)).ToList();

            var routeValues = new Dictionary<string, string>();
            if (unreadOnly) {
                routeValues["unreadOnly"] = "true";
            }

            var viewModel = new NotificationsViewModel {
                Notifications = items,
                UnreadOnly = unreadOnly,
                UnreadCount = unreadCount,
                StatusMessage = StatusMessage,
                Pagination = new PaginationViewModel {
                    Controller = "Manage",
                    Action = nameof(Notifications),
                    HasPrevious = resolvedSkip > 0,
                    HasNext = resolvedSkip + items.Count < totalCount,
                    TotalCount = totalCount,
                    Skip = resolvedSkip,
                    PreviousSkip = Math.Max(0, resolvedSkip - NotificationsPageSize),
                    NextSkip = resolvedSkip + NotificationsPageSize,
                    CurrentCount = items.Count,
                    PageSize = NotificationsPageSize,
                    RouteValues = routeValues
                }
            };

            return View(viewModel);
        }

        [HttpGet]
        public async Task<IActionResult> OpenNotification(long id) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var isAdmin = User.IsInRole("Admin");
            var targetUrl = await _notificationService.MarkReadAndResolveTargetUrlAsync(id, user.Id, isAdmin);
            if (!string.IsNullOrEmpty(targetUrl) && Url.IsLocalUrl(targetUrl)) {
                return LocalRedirect(targetUrl);
            }

            StatusMessage = _localizer["Manage_Notifications_TargetUnavailable"];
            return RedirectToAction(nameof(Notifications));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> MarkAllNotificationsRead(bool unreadOnly = false) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            await _notificationService.MarkAllReadAsync(user.Id);
            StatusMessage = _localizer["Manage_Notifications_MarkedAllRead"];
            return unreadOnly
                ? RedirectToAction(nameof(Notifications), new { unreadOnly = true })
                : RedirectToAction(nameof(Notifications));
        }

        private NotificationItemViewModel BuildNotificationItemViewModel(
            Notification notification,
            ApplicationUser currentUser,
            bool isAdult,
            bool isAdmin) {

            var actorName = notification.ActorUser == null
                ? _localizer["Common_UnknownUser"].Value
                : notification.ActorUser.IsWithdrawn
                    ? $"{notification.ActorUser.UserName}({_localizer["Common_WithdrawnUser"].Value})"
                    : (notification.ActorUser.UserName ?? _localizer["Common_UnknownUser"].Value);

            var actorAvatarId = notification.ActorUser is { IsWithdrawn: false }
                ? notification.ActorUser.ActiveAvatarImageId
                : null;

            var isZoningRestricted = false;
            if (notification.Post != null
                && notification.Post.UserId != currentUser.Id
                && !isAdmin
                && ((notification.Post.IsSexual && !(isAdult && currentUser.ShowSexual))
                    || (notification.Post.IsViolence && !(isAdult && currentUser.ShowViolence)))) {
                isZoningRestricted = true;
            }

            var reactionLabel = notification.ReactionType?.GetDisplayName() ?? string.Empty;
            string summaryText = notification.Type switch {
                NotificationType.NewMessage when notification.Conversation?.IsGroup == true && !string.IsNullOrWhiteSpace(notification.Conversation.Title)
                    => string.Format(_localizer["Notification_Summary_NewGroupMessage"].Value, actorName, TruncateText(notification.Conversation.Title, 30)),
                NotificationType.NewMessage
                    => string.Format(_localizer["Notification_Summary_NewMessage"].Value, actorName),
                NotificationType.MessageReply
                    => string.Format(_localizer["Notification_Summary_MessageReply"].Value, actorName),
                NotificationType.PostComment when !isZoningRestricted && notification.Post != null && !string.IsNullOrWhiteSpace(notification.Post.Subject)
                    => string.Format(_localizer["Notification_Summary_PostCommentWithTitle"].Value, actorName, TruncateText(notification.Post.Subject, 30)),
                NotificationType.PostComment
                    => string.Format(_localizer["Notification_Summary_PostComment"].Value, actorName),
                NotificationType.CommentReply
                    => string.Format(_localizer["Notification_Summary_CommentReply"].Value, actorName),
                NotificationType.PostReaction
                    => string.Format(_localizer["Notification_Summary_PostReaction"].Value, actorName, reactionLabel),
                NotificationType.CommentReaction
                    => string.Format(_localizer["Notification_Summary_CommentReaction"].Value, actorName, reactionLabel),
                NotificationType.MessageReaction
                    => string.Format(_localizer["Notification_Summary_MessageReaction"].Value, actorName, reactionLabel),
                _ => actorName
            };

            string? previewText = null;
            bool isTargetAvailable;

            if (isZoningRestricted) {
                previewText = _localizer["Notification_Preview_ZoningHidden"].Value;
                isTargetAvailable = false;
            } else {
                switch (notification.Type) {
                    case NotificationType.NewMessage:
                    case NotificationType.MessageReply:
                    case NotificationType.MessageReaction:
                        isTargetAvailable = notification.ConversationId != null && notification.Conversation != null;
                        if (notification.Message != null) {
                            if (notification.Message.IsDeleted) {
                                previewText = _localizer["Message_Deleted"].Value;
                            } else if (!string.IsNullOrWhiteSpace(notification.Message.Body)) {
                                previewText = TruncateText(notification.Message.Body, 80);
                            } else if (!string.IsNullOrWhiteSpace(notification.Message.Subject)) {
                                previewText = TruncateText(notification.Message.Subject, 80);
                            } else if (notification.Message.MessageImages.Count > 0) {
                                previewText = _localizer["Message_ImageAttachLabel"].Value;
                            }
                        }
                        break;

                    case NotificationType.PostComment:
                    case NotificationType.CommentReply:
                    case NotificationType.CommentReaction:
                        isTargetAvailable = notification.PostId != null && notification.Post != null;
                        if (notification.Comment != null) {
                            if (notification.Comment.IsDeleted) {
                                previewText = _localizer["Comment_DeletedText"].Value;
                            } else if (!string.IsNullOrWhiteSpace(notification.Comment.Text)) {
                                var plain = notification.Comment.UseMarkdown
                                    ? _markdownService.ToPlainText(notification.Comment.Text)
                                    : notification.Comment.Text;
                                previewText = TruncateText(plain, 80);
                            } else if (notification.Comment.CommentImages.Count > 0) {
                                previewText = _localizer["Message_ImageAttachLabel"].Value;
                            }
                        }
                        break;

                    case NotificationType.PostReaction:
                        isTargetAvailable = notification.PostId != null && notification.Post != null;
                        if (notification.Post != null) {
                            if (!string.IsNullOrWhiteSpace(notification.Post.Subject)) {
                                previewText = TruncateText(notification.Post.Subject, 80);
                            } else if (!string.IsNullOrWhiteSpace(notification.Post.Body)) {
                                var plain = notification.Post.UseMarkdown
                                    ? _markdownService.ToPlainText(notification.Post.Body)
                                    : notification.Post.Body;
                                previewText = TruncateText(plain, 80);
                            }
                        }
                        break;

                    default:
                        isTargetAvailable = false;
                        break;
                }
            }

            return new NotificationItemViewModel {
                Id = notification.Id,
                Type = notification.Type,
                ReactionType = notification.ReactionType,
                IsRead = notification.IsRead,
                CreatedAt = notification.CreatedAt,
                ActorDisplayName = actorName,
                ActorAvatarImageId = actorAvatarId,
                SummaryText = summaryText,
                PreviewText = previewText,
                IsTargetAvailable = isTargetAvailable
            };
        }

        private static string? NormalizeCulture(string? culture) {
            if (string.Equals(culture, "ja", StringComparison.OrdinalIgnoreCase)) return "ja";
            if (string.Equals(culture, "en", StringComparison.OrdinalIgnoreCase)) return "en";
            return null;
        }

        private static string? NormalizeColorMode(string? colorMode) {
            if (string.Equals(colorMode, "auto", StringComparison.OrdinalIgnoreCase)) return "auto";
            if (string.Equals(colorMode, "light", StringComparison.OrdinalIgnoreCase)) return "light";
            if (string.Equals(colorMode, "dark", StringComparison.OrdinalIgnoreCase)) return "dark";
            return null;
        }

        private static string TruncateText(string text, int maxLength) {
            if (string.IsNullOrWhiteSpace(text)) {
                return string.Empty;
            }
            var normalized = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
            return normalized.Length <= maxLength ? normalized : normalized.Substring(0, maxLength) + "...";
        }


        private async Task<Image> SaveProfileImageAsync(ApplicationUser user, IFormFile file) {
            var processed = await _imageProcessingService.ProcessAndOptimizeImageAsync(file);
            var storageKey = $"{user.Id}/{Guid.NewGuid():N}.webp";
            using var uploadStream = new System.IO.MemoryStream(processed.Data);
            await _r2StorageService.UploadFileAsync(uploadStream, storageKey, processed.ContentType);

            var image = new Image {
                UserId = user.Id,
                Name = System.IO.Path.GetFileNameWithoutExtension(file.FileName) + ".webp",
                StorageKey = storageKey,
                ContentType = processed.ContentType,
                FileSize = processed.FileSize,
                Width = processed.Width,
                Height = processed.Height,
                Alt = string.Empty
            };
            image.UserImages.Add(new UserImage { UserId = user.Id, Image = image });
            _context.Images.Add(image);
            await _context.SaveChangesAsync();
            return image;
        }

        [HttpGet]
        public async Task<IActionResult> Backup() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var now = DateTime.UtcNow;
            var recent = await _context.BackupRequests
                .AsNoTracking()
                .Where(b => b.UserId == user.Id)
                .OrderByDescending(b => b.RequestedAt)
                .Take(5)
                .ToListAsync();

            var latest = recent.FirstOrDefault();
            var hasActive = recent.Any(b => b.Status is BackupRequestStatus.Pending or BackupRequestStatus.Processing);
            var cooldownDays = Math.Max(0, _backupConf.CooldownDays);
            var latestNonCancelled = recent.FirstOrDefault(b =>
                b.Status is BackupRequestStatus.Pending or BackupRequestStatus.Processing or BackupRequestStatus.Completed or BackupRequestStatus.Expired);

            DateTime? nextAvailableAt = null;
            if (latestNonCancelled != null && cooldownDays > 0) {
                var candidate = latestNonCancelled.RequestedAt.AddDays(cooldownDays);
                if (candidate > now) {
                    nextAvailableAt = candidate;
                }
            }

            var maxArchiveBytes = _backupConf.MaxArchiveSizeBytes > 0
                ? _backupConf.MaxArchiveSizeBytes
                : BackupConf.DefaultMaxArchiveSizeBytes;

            var model = new BackupViewModel {
                BackupEnabled = _backupConf.Enabled,
                IsEmailConfirmed = user.EmailConfirmed,
                HasActiveRequest = hasActive,
                NextAvailableAt = nextAvailableAt,
                CanRequestBackup = _backupConf.Enabled
                    && user.EmailConfirmed
                    && !hasActive
                    && (!nextAvailableAt.HasValue || nextAvailableAt.Value <= now),
                CooldownDays = cooldownDays,
                RetentionDays = Math.Max(1, _backupConf.RetentionDays),
                MaxArchiveSizeMb = (int)Math.Max(1, Math.Round(maxArchiveBytes / (1024.0 * 1024.0))),
                LatestRequest = latest,
                RecentRequests = recent,
                StatusMessage = StatusMessage
            };

            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RequestBackup() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            if (!_backupConf.Enabled) {
                StatusMessage = _localizer["Manage_Backup_Disabled"];
                return RedirectToAction(nameof(Backup));
            }

            if (!user.EmailConfirmed) {
                StatusMessage = _localizer["Manage_Backup_EmailNotConfirmed"];
                return RedirectToAction(nameof(Backup));
            }

            var now = DateTime.UtcNow;
            var hasActive = await _context.BackupRequests
                .AsNoTracking()
                .AnyAsync(b => b.UserId == user.Id
                    && (b.Status == BackupRequestStatus.Pending || b.Status == BackupRequestStatus.Processing));
            if (hasActive) {
                StatusMessage = _localizer["Manage_Backup_InProgress"];
                return RedirectToAction(nameof(Backup));
            }

            var cooldownDays = Math.Max(0, _backupConf.CooldownDays);
            if (cooldownDays > 0) {
                var latest = await _context.BackupRequests
                    .AsNoTracking()
                    .Where(b => b.UserId == user.Id
                        && (b.Status == BackupRequestStatus.Pending
                            || b.Status == BackupRequestStatus.Processing
                            || b.Status == BackupRequestStatus.Completed
                            || b.Status == BackupRequestStatus.Expired))
                    .OrderByDescending(b => b.RequestedAt)
                    .FirstOrDefaultAsync();

                if (latest != null && latest.RequestedAt.AddDays(cooldownDays) > now) {
                    StatusMessage = _localizer["Manage_Backup_CooldownNotice"];
                    return RedirectToAction(nameof(Backup));
                }
            }

            var request = new BackupRequest {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                Status = BackupRequestStatus.Pending,
                RequestedAt = now
            };

            _context.BackupRequests.Add(request);
            try {
                await _context.SaveChangesAsync();
            } catch (DbUpdateException ex) {
                _logger.LogWarning(ex, "Concurrent backup request blocked for user '{UserId}'.", user.Id);
                StatusMessage = _localizer["Manage_Backup_InProgress"];
                return RedirectToAction(nameof(Backup));
            }

            _auditLogger.LogAccountLifecycle(HttpContext, "BackupRequested", user.Id, "BackupRequest", request.Id.ToString());
            StatusMessage = _localizer["Manage_Backup_Requested"];
            return RedirectToAction(nameof(Backup));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DownloadBackup(Guid id) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            var backup = await _context.BackupRequests
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == id && b.UserId == user.Id);

            if (backup == null) {
                return NotFound();
            }

            var now = DateTime.UtcNow;
            if (backup.Status != BackupRequestStatus.Completed
                || string.IsNullOrWhiteSpace(backup.ArchiveStorageKey)
                || !backup.ExpiresAt.HasValue
                || backup.ExpiresAt.Value <= now) {
                StatusMessage = _localizer["Manage_Backup_DownloadUnavailable"];
                return RedirectToAction(nameof(Backup));
            }

            var expiry = TimeSpan.FromMinutes(Math.Max(1, _backupConf.PresignedUrlExpiryMinutes));
            var completedDate = (backup.CompletedAt ?? now).ToUniversalTime();
            var fileName = $"meguri-backup-{completedDate:yyyyMMdd}.zip";
            var signedUrl = await _r2StorageService.GetPreSignedDownloadUrlAsync(backup.ArchiveStorageKey, expiry, fileName);
            _auditLogger.LogAccountLifecycle(HttpContext, "BackupDownloaded", user.Id, "BackupRequest", backup.Id.ToString());
            return Redirect(signedUrl);
        }

        [HttpGet]
        public async Task<IActionResult> Withdraw() {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            return View(new WithdrawViewModel {
                HasPassword = await _userManager.HasPasswordAsync(user)
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Withdraw(WithdrawViewModel model) {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) {
                return await SignOutAndRedirectToLoginAsync();
            }

            model.HasPassword = await _userManager.HasPasswordAsync(user);
            if (model.HasPassword && (string.IsNullOrEmpty(model.Password) || !await _userManager.CheckPasswordAsync(user, model.Password))) {
                ModelState.AddModelError(nameof(model.Password), _localizer["Manage_Withdraw_InvalidPassword"]);
            }
            if (!ModelState.IsValid) {
                return View(model);
            }

            // 投稿（投稿画像の関連はカスケード削除）
            var posts = await _context.Posts
                .Where(p => p.UserId == user.Id)
                .Include(p => p.PostImages)
                .ThenInclude(pi => pi.Image)
                .ToListAsync();

            // ユーザープロフィール画像
            var userImages = await _context.UserImages
                .Where(ui => ui.UserId == user.Id)
                .Include(ui => ui.Image)
                .ToListAsync();

            // 投稿・プロフィール・ヘッダー・メッセージ添付など、ユーザーがアップロードした全画像
            var images = await _context.Images
                .Where(i => i.UserId == user.Id)
                .ToListAsync();

            var storageKeys = images
                .Where(i => !string.IsNullOrEmpty(i.StorageKey))
                .Select(i => i.StorageKey)
                .ToList();

            user.ActiveAvatarImageId = null;
            user.HeaderImageId = null;
            user.IsProfilePublic = false;
            user.ShowSexual = false;
            user.ShowViolence = false;
            user.ExternalUrls = string.Empty;
            var activeBackups = await _context.BackupRequests
                .Where(b => b.UserId == user.Id && (b.Status == BackupRequestStatus.Pending || b.Status == BackupRequestStatus.Processing || b.Status == BackupRequestStatus.Completed))
                .ToListAsync();
            foreach (var backup in activeBackups) {
                backup.Status = BackupRequestStatus.Cancelled;
                backup.ArchiveStorageKey = null;
            }

            var recipientNotifications = await _context.Notifications
                .Where(n => n.RecipientUserId == user.Id)
                .ToListAsync();

            _context.Notifications.RemoveRange(recipientNotifications);
            _context.Posts.RemoveRange(posts);            _context.Images.RemoveRange(images);

            // 論理削除（ユーザー名は残し、メールアドレスは再利用可能にする）
            user.IsWithdrawn = true;
            user.Email = null;
            user.NormalizedEmail = null;
            user.EmailConfirmed = false;
            user.PhoneNumber = null;
            user.PhoneNumberConfirmed = false;
            user.Bio = string.Empty;
            user.PasswordHash = null;
            user.TwoFactorEnabled = false;
            user.LockoutEnabled = true;
            user.LockoutEnd = DateTimeOffset.MaxValue;

            var result = await _userManager.UpdateAsync(user);
            if (!result.Succeeded) {
                AddErrors(result);
                return View(model);
            }

            foreach (var login in await _userManager.GetLoginsAsync(user)) {
                await _userManager.RemoveLoginAsync(user, login.LoginProvider, login.ProviderKey);
            }
            var claims = await _userManager.GetClaimsAsync(user);
            if (claims.Count > 0) {
                await _userManager.RemoveClaimsAsync(user, claims);
            }
            var roles = await _userManager.GetRolesAsync(user);
            if (roles.Count > 0) {
                await _userManager.RemoveFromRolesAsync(user, roles);
            }
            await _userManager.RemoveAuthenticationTokenAsync(user, "[AspNetUserStore]", "AuthenticatorKey");
            await _userManager.RemoveAuthenticationTokenAsync(user, "[AspNetUserStore]", "RecoveryCodes");

            foreach (var key in storageKeys) {
                try {
                    await _r2StorageService.DeleteFileAsync(key);
                } catch (Exception ex) {
                    _logger.LogWarning(ex, "Failed to delete storage file '{Key}' while withdrawing user '{UserId}'.", key, user.Id);
                }
            }

            try {
                await _r2StorageService.DeleteByPrefixAsync($"{user.Id}/");
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Failed to delete storage folder for user '{UserId}'.", user.Id);
            }

            try {
                await _r2StorageService.DeleteByPrefixAsync($"backups/{user.Id}/");
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Failed to delete backup folder for user '{UserId}'.", user.Id);
            }

            await _userManager.UpdateSecurityStampAsync(user);
            await _signInManager.SignOutAsync();
            _logger.LogInformation("User with ID '{UserId}' withdrew.", user.Id);
            _auditLogger.LogAccountLifecycle(HttpContext, "AccountWithdrawn", user.Id, "User", user.Id);
            return RedirectToAction(nameof(HomeController.Index), "Home");
        }

        #region Helpers

        private void AddErrors(IdentityResult result) {
            foreach (var error in result.Errors) {
                ModelState.AddModelError(string.Empty, error.Description);
            }
        }

        private string FormatKey(string unformattedKey) {
            var result = new StringBuilder();
            int currentPosition = 0;
            while (currentPosition + 4 < unformattedKey.Length) {
                result.Append(unformattedKey.Substring(currentPosition, 4)).Append(" ");
                currentPosition += 4;
            }
            if (currentPosition < unformattedKey.Length) {
                result.Append(unformattedKey.Substring(currentPosition));
            }

            return result.ToString().ToLowerInvariant();
        }

        private string GenerateQrCodeUri(string email, string unformattedKey) {
            return string.Format(
                AuthenticatorUriFormat,
                _urlEncoder.Encode("Meguri"),
                _urlEncoder.Encode(email),
                unformattedKey);
        }

        private async Task LoadSharedKeyAndQrCodeUriAsync(ApplicationUser user, EnableAuthenticatorViewModel model) {
            var unformattedKey = await _userManager.GetAuthenticatorKeyAsync(user);
            if (string.IsNullOrEmpty(unformattedKey)) {
                await _userManager.ResetAuthenticatorKeyAsync(user);
                unformattedKey = await _userManager.GetAuthenticatorKeyAsync(user);
            }

            model.SharedKey = FormatKey(unformattedKey);
            model.AuthenticatorUri = GenerateQrCodeUri(user.Email, unformattedKey);
        }

        #endregion
    }
}
