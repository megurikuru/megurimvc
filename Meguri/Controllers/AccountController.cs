using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Meguri.Models;
using Meguri.Data;
using Meguri.Services;
using Microsoft.EntityFrameworkCore;
using Meguri.ViewModels.Account;
using Meguri.ViewModels.Shared;
using Microsoft.Extensions.Localization;

namespace Meguri.Controllers {
    [Authorize]
    [Route("[controller]/[action]")]
    public class AccountController : Controller {
        private static readonly ApplicationUser DummyTimingUser = new() { UserName = "dummy" };
        private static readonly string DummyPasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(DummyTimingUser, "DummyPassword123!");

        private readonly UserManager<ApplicationUser> _userManager;
        private readonly SignInManager<ApplicationUser> _signInManager;
        private readonly IAppEmailSender _emailSender;
        private readonly ILogger _logger;
        private readonly ApplicationDbContext _context;
        private readonly IStringLocalizer<SharedResource> _localizer;
        private readonly ITurnstileService _turnstileService;
        private readonly IModerationRoleService? _moderationRoleService;
        private readonly IAuditLogger _auditLogger;

        public AccountController(
            UserManager<ApplicationUser> userManager,
            SignInManager<ApplicationUser> signInManager,
            IAppEmailSender emailSender,
            ILogger<AccountController> logger,
            ApplicationDbContext context,
            IStringLocalizer<SharedResource> localizer,
            ITurnstileService turnstileService,
            IModerationRoleService? moderationRoleService = null,
            IAuditLogger? auditLogger = null) {
            _localizer = localizer;
            _context = context;
            _userManager = userManager;
            _signInManager = signInManager;
            _emailSender = emailSender;
            _logger = logger;
            _turnstileService = turnstileService;
            _moderationRoleService = moderationRoleService;
            _auditLogger = auditLogger ?? NullAuditLogger.Instance;
        }

        [TempData]
        public string ErrorMessage { get; set; }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> Login(string returnUrl = null) {
            // Clear the existing external cookie to ensure a clean login process
            await HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

            ViewData["ReturnUrl"] = returnUrl;
            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting(PasswordLoginRateLimitConf.PolicyName)]
        public async Task<IActionResult> Login(LoginViewModel model, [FromForm(Name = "cf-turnstile-response")] string? turnstileToken = null, string returnUrl = null) {
            ViewData["ReturnUrl"] = returnUrl;
            if (!await _turnstileService.VerifyAsync(turnstileToken, "login", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted)) {
                _auditLogger.LogAuthFailure(HttpContext, "PasswordLogin", userId: null, reason: "TurnstileFailed");
                ModelState.AddModelError(string.Empty, _localizer["Account_Error_TurnstileFailed"]);
                return View(model);
            }
            if (ModelState.IsValid) {
                // UserNameベースでログインする
                var existingUser = await _userManager.FindByNameAsync(model.UserName);
                if (existingUser == null) {
                    // ユーザー存在有無による応答時間差（タイミング攻撃）を防ぐためダミーハッシュを検証する
                    _userManager.PasswordHasher.VerifyHashedPassword(DummyTimingUser, DummyPasswordHash, model.Password);
                    _auditLogger.LogAuthFailure(HttpContext, "PasswordLogin", userId: null, reason: "UserNotFound");
                    ModelState.AddModelError(string.Empty, _localizer["Account_InvalidLoginAttempt"]);
                    return View(model);
                }
                if (existingUser.IsWithdrawn) {
                    _auditLogger.LogAuthFailure(HttpContext, "PasswordLogin", existingUser.Id, reason: "UserWithdrawn");
                    ModelState.AddModelError(string.Empty, _localizer["Account_Error_UserWithdrawn"]);
                    return View(model);
                }
                if (existingUser.IsSuspended) {
                    _logger.LogWarning("Suspended user attempted password login.");
                    _auditLogger.LogAuthFailure(HttpContext, "PasswordLogin", existingUser.Id, reason: "UserSuspended");
                    return RedirectToAction(nameof(Lockout));
                }
                var result = await _signInManager.PasswordSignInAsync(existingUser, model.Password, model.RememberMe, lockoutOnFailure: true);
                if (result.Succeeded) {
                    _logger.LogInformation("User logged in.");
                    _auditLogger.LogAuthSuccess(HttpContext, "PasswordLogin", existingUser.Id);
                    return RedirectToLocal(returnUrl);
                }
                if (result.RequiresTwoFactor) {
                    return RedirectToAction(nameof(LoginWith2fa), new { returnUrl, model.RememberMe });
                }
                if (result.IsLockedOut) {
                    _logger.LogWarning("User account locked out.");
                    _auditLogger.LogAuthFailure(HttpContext, "PasswordLogin", existingUser.Id, reason: "LockedOut");
                    return RedirectToAction(nameof(Lockout));
                }
                if (result.IsNotAllowed) {
                    // E-Mail未確認のユーザーがログインしようとした場合
                    _auditLogger.LogAuthFailure(HttpContext, "PasswordLogin", existingUser.Id, reason: "EmailNotConfirmed");
                    ModelState.AddModelError(string.Empty, _localizer["Account_Error_EmailNotConfirmed"]);
                    return View(model);
                }
                else {
                    _auditLogger.LogAuthFailure(HttpContext, "PasswordLogin", existingUser.Id, reason: "InvalidPassword");
                    ModelState.AddModelError(string.Empty, _localizer["Account_InvalidLoginAttempt"]);
                    return View(model);
                }
            }

            // If we got this far, something failed, redisplay form
            return View(model);
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting(PasskeyRateLimitConf.PolicyName)]
        public async Task<IActionResult> PasskeyRequestOptions(string? userName = null) {
            ApplicationUser? user = null;
            if (!string.IsNullOrWhiteSpace(userName)) {
                user = await _userManager.FindByNameAsync(userName.Trim());
            }
            var optionsJson = await _signInManager.MakePasskeyRequestOptionsAsync(user);
            return Content(optionsJson, "application/json");
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting(PasskeyRateLimitConf.PolicyName)]
        public async Task<IActionResult> PasskeyLogin(string credentialJson, string? userName = null, [FromForm(Name = "cf-turnstile-response")] string? turnstileToken = null, bool rememberMe = false, string returnUrl = null) {
            ViewData["ReturnUrl"] = returnUrl;
            if (!await _turnstileService.VerifyAsync(turnstileToken, "login", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted)) {
                _auditLogger.LogAuthFailure(HttpContext, "PasskeyLogin", userId: null, reason: "TurnstileFailed");
                ModelState.AddModelError(string.Empty, _localizer["Account_Error_TurnstileFailed"]);
                return View(nameof(Login), new LoginViewModel { UserName = userName, RememberMe = rememberMe });
            }

            if (string.IsNullOrEmpty(credentialJson)) {
                _auditLogger.LogAuthFailure(HttpContext, "PasskeyLogin", userId: null, reason: "MissingCredential");
                ModelState.AddModelError(string.Empty, _localizer["Account_Login_PasskeyFailed"]);
                return View(nameof(Login), new LoginViewModel { UserName = userName, RememberMe = rememberMe });
            }

            PasskeyAssertionResult<ApplicationUser>? assertion = null;
            try {
                assertion = await _signInManager.PerformPasskeyAssertionAsync(credentialJson);
            } catch (Exception ex) {
                _logger.LogWarning(ex, "Passkey assertion threw an exception.");
            }
            var user = assertion?.Succeeded == true ? assertion.User : null;
            if (user == null || user.IsWithdrawn) {
                _auditLogger.LogAuthFailure(HttpContext, "PasskeyLogin", user?.Id, reason: user?.IsWithdrawn == true ? "UserWithdrawn" : "InvalidAssertion");
                ModelState.AddModelError(string.Empty, _localizer["Account_Login_PasskeyFailed"]);
                return View(nameof(Login), new LoginViewModel { UserName = userName, RememberMe = rememberMe });
            }
            if (user.IsSuspended) {
                _logger.LogWarning("Suspended user attempted passkey login.");
                _auditLogger.LogAuthFailure(HttpContext, "PasskeyLogin", user.Id, reason: "UserSuspended");
                return RedirectToAction(nameof(Lockout));
            }

            if (!await _signInManager.CanSignInAsync(user)) {
                _auditLogger.LogAuthFailure(HttpContext, "PasskeyLogin", user.Id, reason: "EmailNotConfirmed");
                ModelState.AddModelError(string.Empty, _localizer["Account_Error_EmailNotConfirmed"]);
                return View(nameof(Login), new LoginViewModel { UserName = userName, RememberMe = rememberMe });
            }
            if (await _userManager.IsLockedOutAsync(user)) {
                _auditLogger.LogAuthFailure(HttpContext, "PasskeyLogin", user.Id, reason: "LockedOut");
                return RedirectToAction(nameof(Lockout));
            }

            // サインカウント等を更新してからサインイン（Passkeyは多要素認証済みのため2FAは求めない）
            await _userManager.AddOrUpdatePasskeyAsync(user, assertion!.Passkey);
            await _signInManager.SignInAsync(user, rememberMe, "passkey");
            _logger.LogInformation("User logged in with a passkey.");
            _auditLogger.LogAuthSuccess(HttpContext, "PasskeyLogin", user.Id);
            return RedirectToLocal(returnUrl);
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> LoginWith2fa(bool rememberMe, string returnUrl = null) {
            // Ensure the user has gone through the username & password screen first
            var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();

            if (user == null) {
                throw new ApplicationException($"Unable to load two-factor authentication user.");
            }

            var model = new LoginWith2faViewModel { RememberMe = rememberMe };
            ViewData["ReturnUrl"] = returnUrl;

            return View(model);
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting(PasswordLoginRateLimitConf.PolicyName)]
        public async Task<IActionResult> LoginWith2fa(LoginWith2faViewModel model, bool rememberMe, string returnUrl = null) {
            if (!ModelState.IsValid) {
                return View(model);
            }

            var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
            if (user == null) {
                throw new ApplicationException($"Unable to load user with ID '{_userManager.GetUserId(User)}'.");
            }
            if (user.IsSuspended || user.IsWithdrawn) {
                _auditLogger.LogAuthFailure(HttpContext, "TwoFactorLogin", user.Id, reason: user.IsSuspended ? "UserSuspended" : "UserWithdrawn");
                return RedirectToAction(nameof(Lockout));
            }

            var authenticatorCode = model.TwoFactorCode.Replace(" ", string.Empty).Replace("-", string.Empty);

            var result = await _signInManager.TwoFactorAuthenticatorSignInAsync(authenticatorCode, rememberMe, model.RememberMachine);

            if (result.Succeeded) {
                _logger.LogInformation("User with ID {UserId} logged in with 2fa.", user.Id);
                _auditLogger.LogAuthSuccess(HttpContext, "TwoFactorLogin", user.Id);
                return RedirectToLocal(returnUrl);
            } else if (result.IsLockedOut) {
                _logger.LogWarning("User with ID {UserId} account locked out.", user.Id);
                _auditLogger.LogAuthFailure(HttpContext, "TwoFactorLogin", user.Id, reason: "LockedOut");
                return RedirectToAction(nameof(Lockout));
            } else {
                _logger.LogWarning("Invalid authenticator code entered for user with ID {UserId}.", user.Id);
                _auditLogger.LogAuthFailure(HttpContext, "TwoFactorLogin", user.Id, reason: "InvalidAuthenticatorCode");
                ModelState.AddModelError(string.Empty, _localizer["Account_Error_InvalidAuthenticatorCode"]);
                return View();
            }
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> LoginWithRecoveryCode(string returnUrl = null) {
            // Ensure the user has gone through the username & password screen first
            var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
            if (user == null) {
                throw new ApplicationException($"Unable to load two-factor authentication user.");
            }

            ViewData["ReturnUrl"] = returnUrl;

            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting(PasswordLoginRateLimitConf.PolicyName)]
        public async Task<IActionResult> LoginWithRecoveryCode(LoginWithRecoveryCodeViewModel model, string returnUrl = null) {
            if (!ModelState.IsValid) {
                return View(model);
            }

            var user = await _signInManager.GetTwoFactorAuthenticationUserAsync();
            if (user == null) {
                throw new ApplicationException($"Unable to load two-factor authentication user.");
            }
            if (user.IsSuspended || user.IsWithdrawn) {
                _auditLogger.LogAuthFailure(HttpContext, "RecoveryCodeLogin", user.Id, reason: user.IsSuspended ? "UserSuspended" : "UserWithdrawn");
                return RedirectToAction(nameof(Lockout));
            }

            var recoveryCode = model.RecoveryCode.Replace(" ", string.Empty);

            var result = await _signInManager.TwoFactorRecoveryCodeSignInAsync(recoveryCode);

            if (result.Succeeded) {
                _logger.LogInformation("User with ID {UserId} logged in with a recovery code.", user.Id);
                _auditLogger.LogAuthSuccess(HttpContext, "RecoveryCodeLogin", user.Id);
                return RedirectToLocal(returnUrl);
            }
            if (result.IsLockedOut) {
                _logger.LogWarning("User with ID {UserId} account locked out.", user.Id);
                _auditLogger.LogAuthFailure(HttpContext, "RecoveryCodeLogin", user.Id, reason: "LockedOut");
                return RedirectToAction(nameof(Lockout));
            } else {
                _logger.LogWarning("Invalid recovery code entered for user with ID {UserId}", user.Id);
                _auditLogger.LogAuthFailure(HttpContext, "RecoveryCodeLogin", user.Id, reason: "InvalidRecoveryCode");
                ModelState.AddModelError(string.Empty, _localizer["Account_Error_InvalidRecoveryCode"]);
                return View();
            }
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult Lockout() {
            return View();
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult Register(string returnUrl = null) {
            ViewData["ReturnUrl"] = returnUrl;
            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Register(RegisterViewModel model, [FromForm(Name = "cf-turnstile-response")] string? turnstileToken = null, string returnUrl = null) {
            ViewData["ReturnUrl"] = returnUrl;
            if (!await _turnstileService.VerifyAsync(turnstileToken, "signup", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted)) {
                _auditLogger.LogAuthFailure(HttpContext, "Register", userId: null, reason: "TurnstileFailed");
                ModelState.AddModelError(string.Empty, _localizer["Account_Error_TurnstileFailed"]);
                return View(model);
            }
            if (ModelState.IsValid) {
                var withdrawnUser = await _userManager.FindByNameAsync(model.UserName);
                if (withdrawnUser != null && withdrawnUser.IsWithdrawn) {
                    ModelState.AddModelError(nameof(model.UserName), _localizer["Account_Error_UnavailableUserName"]);
                    return View(model);
                }
                var user = new ApplicationUser { UserName = model.UserName, Email = model.Email, DateOfBirth = model.DateOfBirth };
                var validationErrors = await ValidateRegistrationUserAsync(user, model.Password);
                if (validationErrors.Count > 0) {
                    AddErrors(IdentityResult.Failed(validationErrors.ToArray()));
                    return View(model);
                }

                var existingByEmail = await FindUserByEmailAsync(model.Email);
                if (existingByEmail != null) {
                    // ユーザー存在有無による応答時間差（タイミング攻撃）を防ぐためダミーハッシュを計算する
                    _userManager.PasswordHasher.HashPassword(DummyTimingUser, model.Password);
                    await SendAlreadyRegisteredEmailAsync(existingByEmail.Email ?? model.Email);
                    _logger.LogInformation("Registration attempted with an already registered email address.");
                    _auditLogger.LogAccountLifecycle(HttpContext, "RegisterDuplicateEmail", existingByEmail.Id);
                    return RedirectToAction(nameof(RegisterConfirmation));
                }

                var result = await _userManager.CreateAsync(user, model.Password);
                if (result.Succeeded) {
                    _logger.LogInformation("User created a new account with password.");
                    _auditLogger.LogAccountLifecycle(HttpContext, "AccountRegistered", user.Id, "User", user.Id, "Method=Password");

                    if (_moderationRoleService != null) {
                        await _moderationRoleService.EnsureAdminRoleIfConfiguredAsync(user);
                    }

                    _context.FandomUsers.Add(new FandomUser { FandomId = 1, UserId = user.Id });
                    await _context.SaveChangesAsync();

                    var code = await _userManager.GenerateEmailConfirmationTokenAsync(user);
                    var callbackUrl = Url.EmailConfirmationLink(user.Id, code, Request.Scheme);
                    await _emailSender.SendConfirmationLinkAsync(user, model.Email, callbackUrl);

                    // E-Mail確認が必須なので、自動ログインせずに確認画面へリダイレクト
                    return RedirectToAction(nameof(RegisterConfirmation));
                }
                if (result.Errors.All(e => e.Code == nameof(IdentityErrorDescriber.DuplicateEmail))) {
                    await SendAlreadyRegisteredEmailAsync(model.Email);
                    _logger.LogInformation("Registration attempted with an already registered email address.");
                    return RedirectToAction(nameof(RegisterConfirmation));
                }
                AddErrors(IdentityResult.Failed(result.Errors.Where(e => e.Code != nameof(IdentityErrorDescriber.DuplicateEmail)).ToArray()));
            }

            // If we got this far, something failed, redisplay form
            return View(model);
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting(PasskeyRateLimitConf.PolicyName)]
        public async Task<IActionResult> PasskeyRegisterOptions(PasskeyRegisterViewModel model) {
            if (!ModelState.IsValid) {
                var firstError = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .FirstOrDefault();
                return BadRequest(new { message = firstError ?? _localizer["Account_Register_PasskeyFailed"].Value });
            }

            var existingByName = await _userManager.FindByNameAsync(model.UserName);
            if (existingByName != null) {
                if (existingByName.IsWithdrawn) {
                    return BadRequest(new { message = _localizer["Account_Error_UnavailableUserName"].Value });
                }
                return BadRequest(new { message = string.Format(_localizer["Identity_DuplicateUserName"].Value, model.UserName) });
            }

            var candidateUser = new ApplicationUser {
                UserName = model.UserName,
                Email = model.Email,
                DateOfBirth = model.DateOfBirth
            };
            var validationErrors = await ValidateRegistrationUserAsync(candidateUser);
            if (validationErrors.Count > 0) {
                return BadRequest(new { message = validationErrors[0].Description });
            }

            // メールアドレスの重複はユーザー列挙攻撃防止のためここではエラーにせず、PasskeyRegister 側で通知メール送信＋確認画面遷移とする
            var userEntity = new PasskeyUserEntity {
                Id = Guid.NewGuid().ToString(),
                Name = model.UserName,
                DisplayName = model.UserName
            };
            var optionsJson = await _signInManager.MakePasskeyCreationOptionsAsync(userEntity);
            return Content(optionsJson, "application/json");
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        [EnableRateLimiting(PasskeyRateLimitConf.PolicyName)]
        public async Task<IActionResult> PasskeyRegister(PasskeyRegisterViewModel model, [FromForm(Name = "cf-turnstile-response")] string? turnstileToken = null, string returnUrl = null) {
            ViewData["ReturnUrl"] = returnUrl;
            if (!await _turnstileService.VerifyAsync(turnstileToken, "signup", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted)) {
                _auditLogger.LogAuthFailure(HttpContext, "PasskeyRegister", userId: null, reason: "TurnstileFailed");
                ModelState.AddModelError(string.Empty, _localizer["Account_Error_TurnstileFailed"]);
                return View(nameof(Register), new RegisterViewModel { UserName = model.UserName, Email = model.Email, BirthYear = model.BirthYear, BirthMonth = model.BirthMonth, BirthDay = model.BirthDay, PasskeyName = model.PasskeyName, AgreeToTerms = model.AgreeToTerms });
            }

            if (string.IsNullOrEmpty(model.CredentialJson)) {
                ModelState.AddModelError(string.Empty, _localizer["Account_Register_PasskeyFailed"]);
                return View(nameof(Register), new RegisterViewModel { UserName = model.UserName, Email = model.Email, BirthYear = model.BirthYear, BirthMonth = model.BirthMonth, BirthDay = model.BirthDay, PasskeyName = model.PasskeyName, AgreeToTerms = model.AgreeToTerms });
            }

            if (ModelState.IsValid) {
                var withdrawnUser = await _userManager.FindByNameAsync(model.UserName);
                if (withdrawnUser != null && withdrawnUser.IsWithdrawn) {
                    ModelState.AddModelError(nameof(model.UserName), _localizer["Account_Error_UnavailableUserName"]);
                    return View(nameof(Register), new RegisterViewModel { UserName = model.UserName, Email = model.Email, BirthYear = model.BirthYear, BirthMonth = model.BirthMonth, BirthDay = model.BirthDay, PasskeyName = model.PasskeyName, AgreeToTerms = model.AgreeToTerms });
                }

                PasskeyAttestationResult attestation;
                try {
                    attestation = await _signInManager.PerformPasskeyAttestationAsync(model.CredentialJson);
                } catch (Exception ex) {
                    _logger.LogWarning(ex, "Passkey attestation threw an exception.");
                    ModelState.AddModelError(string.Empty, _localizer["Account_Register_PasskeyFailed"]);
                    return View(nameof(Register), new RegisterViewModel { UserName = model.UserName, Email = model.Email, BirthYear = model.BirthYear, BirthMonth = model.BirthMonth, BirthDay = model.BirthDay, PasskeyName = model.PasskeyName, AgreeToTerms = model.AgreeToTerms });
                }

                if (!attestation.Succeeded) {
                    _logger.LogWarning("Passkey registration failed: {Error}", attestation.Failure?.Message);
                    ModelState.AddModelError(string.Empty, _localizer["Account_Register_PasskeyFailed"]);
                    return View(nameof(Register), new RegisterViewModel { UserName = model.UserName, Email = model.Email, BirthYear = model.BirthYear, BirthMonth = model.BirthMonth, BirthDay = model.BirthDay, PasskeyName = model.PasskeyName, AgreeToTerms = model.AgreeToTerms });
                }

                var user = new ApplicationUser {
                    Id = attestation.UserEntity.Id,
                    UserName = model.UserName,
                    Email = model.Email,
                    DateOfBirth = model.DateOfBirth
                };
                var validationErrors = await ValidateRegistrationUserAsync(user);
                if (validationErrors.Count > 0) {
                    AddErrors(IdentityResult.Failed(validationErrors.ToArray()));
                    return View(nameof(Register), new RegisterViewModel { UserName = model.UserName, Email = model.Email, BirthYear = model.BirthYear, BirthMonth = model.BirthMonth, BirthDay = model.BirthDay, PasskeyName = model.PasskeyName, AgreeToTerms = model.AgreeToTerms });
                }

                var existingByEmail = await FindUserByEmailAsync(model.Email);
                if (existingByEmail != null) {
                    await SendAlreadyRegisteredEmailAsync(existingByEmail.Email ?? model.Email);
                    _logger.LogInformation("Passkey registration attempted with an already registered email address.");
                    _auditLogger.LogAccountLifecycle(HttpContext, "RegisterDuplicateEmail", existingByEmail.Id);
                    return RedirectToAction(nameof(RegisterConfirmation));
                }

                var result = await _userManager.CreateAsync(user);
                if (result.Succeeded) {
                    _logger.LogInformation("User created a new account with passkey.");
                    _auditLogger.LogAccountLifecycle(HttpContext, "AccountRegistered", user.Id, "User", user.Id, "Method=Passkey");

                    if (_moderationRoleService != null) {
                        await _moderationRoleService.EnsureAdminRoleIfConfiguredAsync(user);
                    }

                    attestation.Passkey.Name = string.IsNullOrWhiteSpace(model.PasskeyName) ? _localizer["Manage_Passkeys_DefaultName"].Value : model.PasskeyName.Trim();
                    var addPasskeyResult = await _userManager.AddOrUpdatePasskeyAsync(user, attestation.Passkey);
                    if (!addPasskeyResult.Succeeded) {
                        _logger.LogWarning("Failed to associate passkey with user: {Errors}", string.Join(", ", addPasskeyResult.Errors.Select(e => e.Description)));
                    }

                    _context.FandomUsers.Add(new FandomUser { FandomId = 1, UserId = user.Id });
                    await _context.SaveChangesAsync();

                    var code = await _userManager.GenerateEmailConfirmationTokenAsync(user);
                    var callbackUrl = Url.EmailConfirmationLink(user.Id, code, Request.Scheme);
                    await _emailSender.SendConfirmationLinkAsync(user, model.Email, callbackUrl);

                    return RedirectToAction(nameof(RegisterConfirmation));
                }
                if (result.Errors.All(e => e.Code == nameof(IdentityErrorDescriber.DuplicateEmail))) {
                    await SendAlreadyRegisteredEmailAsync(model.Email);
                    _logger.LogInformation("Passkey registration attempted with an already registered email address.");
                    return RedirectToAction(nameof(RegisterConfirmation));
                }
                AddErrors(IdentityResult.Failed(result.Errors.Where(e => e.Code != nameof(IdentityErrorDescriber.DuplicateEmail)).ToArray()));
            }

            return View(nameof(Register), new RegisterViewModel { UserName = model.UserName, Email = model.Email, BirthYear = model.BirthYear, BirthMonth = model.BirthMonth, BirthDay = model.BirthDay, PasskeyName = model.PasskeyName, AgreeToTerms = model.AgreeToTerms });
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult RegisterConfirmation() {
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Logout() {
            var userId = _userManager.GetUserId(User);
            await _signInManager.SignOutAsync();
            _logger.LogInformation("User logged out.");
            _auditLogger.LogAccountLifecycle(HttpContext, "Logout", userId);
            return RedirectToAction(nameof(HomeController.Index), "Home");
        }

        [NonAction]
        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public IActionResult ExternalLogin(string provider, string returnUrl = null) {
            // Request a redirect to the external login provider.
            var redirectUrl = Url.Action(nameof(ExternalLoginCallback), "Account", new { returnUrl });
            var properties = _signInManager.ConfigureExternalAuthenticationProperties(provider, redirectUrl);
            return Challenge(properties, provider);
        }

        [NonAction]
        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> ExternalLoginCallback(string returnUrl = null, string remoteError = null) {
            if (remoteError != null) {
                ErrorMessage = string.Format(_localizer["Account_Error_ExternalProvider"].Value, remoteError);
                return RedirectToAction(nameof(Login));
            }
            var info = await _signInManager.GetExternalLoginInfoAsync();
            if (info == null) {
                return RedirectToAction(nameof(Login));
            }

            var externalUser = await _userManager.FindByLoginAsync(info.LoginProvider, info.ProviderKey);
            if (externalUser != null && externalUser.IsWithdrawn) {
                ErrorMessage = _localizer["Account_Error_UserWithdrawn"].Value;
                return RedirectToAction(nameof(Login));
            }
            if (externalUser != null && externalUser.IsSuspended) {
                return RedirectToAction(nameof(Lockout));
            }

            // Sign in the user with this external login provider if the user already has a login.
            var result = await _signInManager.ExternalLoginSignInAsync(info.LoginProvider, info.ProviderKey, isPersistent: false, bypassTwoFactor: true);
            if (result.Succeeded) {
                _logger.LogInformation("User logged in with {Name} provider.", info.LoginProvider);
                return RedirectToLocal(returnUrl);
            }
            if (result.IsLockedOut) {
                return RedirectToAction(nameof(Lockout));
            } else {
                // If the user does not have an account, then ask the user to create an account.
                ViewData["ReturnUrl"] = returnUrl;
                ViewData["LoginProvider"] = info.LoginProvider;
                var email = info.Principal.FindFirstValue(ClaimTypes.Email);
                return View("ExternalLogin", new ExternalLoginViewModel { Email = email });
            }
        }

        [NonAction]
        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ExternalLoginConfirmation(ExternalLoginViewModel model, string returnUrl = null) {
            if (ModelState.IsValid) {
                // Get the information about the user from the external login provider
                var info = await _signInManager.GetExternalLoginInfoAsync();
                if (info == null) {
                    throw new ApplicationException("Error loading external login information during confirmation.");
                }
                var user = new ApplicationUser { UserName = model.Email, Email = model.Email };
                var result = await _userManager.CreateAsync(user);
                if (result.Succeeded) {
                    _context.FandomUsers.Add(new FandomUser { FandomId = 1, UserId = user.Id });
                    await _context.SaveChangesAsync();
                    result = await _userManager.AddLoginAsync(user, info);
                    if (result.Succeeded) {
                        if (_moderationRoleService != null) {
                            await _moderationRoleService.EnsureAdminRoleIfConfiguredAsync(user);
                        }
                        await _signInManager.SignInAsync(user, isPersistent: false);
                        _logger.LogInformation("User created an account using {Name} provider.", info.LoginProvider);
                        return RedirectToLocal(returnUrl);
                    }
                }
                AddErrors(result);
            }

            ViewData["ReturnUrl"] = returnUrl;
            return View(nameof(ExternalLogin), model);
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> ConfirmEmail(string userId, string code) {
            if (userId == null || code == null) {
                return RedirectToAction(nameof(HomeController.Index), "Home");
            }
            var user = await _userManager.FindByIdAsync(userId);
            if (user == null) {
                throw new ApplicationException($"Unable to load user with ID '{userId}'.");
            }
            var result = await _userManager.ConfirmEmailAsync(user, code);
            if (!result.Succeeded || user.IsWithdrawn) {
                return ErrorView();
            }
            if (user.IsSuspended) {
                return RedirectToAction(nameof(Lockout));
            }
            if (_moderationRoleService != null) {
                await _moderationRoleService.EnsureAdminRoleIfConfiguredAsync(user);
            }
            await _signInManager.SignInAsync(user, isPersistent: false);
            _logger.LogInformation("User confirmed email and signed in.");
            _auditLogger.LogAccountLifecycle(HttpContext, "EmailConfirmed", user.Id, "User", user.Id);
            return RedirectToAction(nameof(HomeController.Index), "Home");
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> ConfirmEmailChange(string? userId, string? email, string? code, bool confirmed = false) {
            if (confirmed) {
                return View();
            }
            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(email) || string.IsNullOrEmpty(code)) {
                return RedirectToAction(nameof(HomeController.Index), "Home");
            }
            var user = await _userManager.FindByIdAsync(userId);
            if (user == null || user.IsWithdrawn) {
                return ErrorView();
            }
            var normalizedEmail = _userManager.NormalizeEmail(email);
            var emailInUse = await _userManager.Users
                .AnyAsync(u => u.Id != user.Id && u.NormalizedEmail == normalizedEmail);
            if (emailInUse) {
                return ErrorView();
            }
            var result = await _userManager.ChangeEmailAsync(user, email, code);
            if (!result.Succeeded) {
                return ErrorView();
            }
            _logger.LogInformation("User with ID '{UserId}' confirmed email change.", user.Id);
            _auditLogger.LogAccountLifecycle(HttpContext, "EmailChangeConfirmed", user.Id, "User", user.Id);
            if (User.Identity?.IsAuthenticated == true && _userManager.GetUserId(User) == user.Id) {
                await _signInManager.RefreshSignInAsync(user);
                TempData["StatusMessage"] = _localizer["Manage_EmailChanged"].Value;
                return RedirectToAction(nameof(ManageController.Index), "Manage");
            }
            return RedirectToAction(nameof(ConfirmEmailChange), new { confirmed = true });
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult ForgotPassword() {
            return View();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model, [FromForm(Name = "cf-turnstile-response")] string? turnstileToken = null) {
            if (!await _turnstileService.VerifyAsync(turnstileToken, "forgot_password", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted)) {
                _auditLogger.LogAuthFailure(HttpContext, "ForgotPassword", userId: null, reason: "TurnstileFailed");
                ModelState.AddModelError(string.Empty, _localizer["Account_Error_TurnstileFailed"]);
                return View(model);
            }
            if (ModelState.IsValid) {
                var user = await _userManager.FindByEmailAsync(model.Email);
                if (user == null || user.IsWithdrawn || user.IsSuspended || !(await _userManager.IsEmailConfirmedAsync(user))) {
                    // Don't reveal that the user does not exist or is not confirmed
                    return RedirectToAction(nameof(ForgotPasswordConfirmation));
                }

                // For more information on how to enable account confirmation and password reset please
                // visit https://go.microsoft.com/fwlink/?LinkID=532713
                var code = await _userManager.GeneratePasswordResetTokenAsync(user);
                var callbackUrl = Url.ResetPasswordCallbackLink(user.Id, code, Request.Scheme);
                await _emailSender.SendPasswordResetLinkAsync(user, model.Email, callbackUrl);
                _auditLogger.LogAccountLifecycle(HttpContext, "PasswordResetRequested", user.Id, "User", user.Id);
                return RedirectToAction(nameof(ForgotPasswordConfirmation));
            }

            // If we got this far, something failed, redisplay form
            return View(model);
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult ForgotPasswordConfirmation() {
            return View();
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult ResetPassword(string userId = null, string code = null) {
            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(code)) {
                throw new ApplicationException("A userId and code must be supplied for password reset.");
            }
            var model = new ResetPasswordViewModel { UserId = userId, Code = code };
            return View(model);
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model) {
            if (!ModelState.IsValid) {
                return View(model);
            }
            if (string.IsNullOrEmpty(model.UserId) || string.IsNullOrEmpty(model.Code)) {
                return RedirectToAction(nameof(ResetPasswordConfirmation));
            }
            var user = await _userManager.FindByIdAsync(model.UserId);
            if (user == null || user.IsWithdrawn || user.IsSuspended) {
                // Don't reveal that the user does not exist or is suspended
                return RedirectToAction(nameof(ResetPasswordConfirmation));
            }
            var result = await _userManager.ResetPasswordAsync(user, model.Code, model.Password);
            if (result.Succeeded) {
                if (!user.IsSuspended && await _userManager.IsLockedOutAsync(user)) {
                    await _userManager.SetLockoutEndDateAsync(user, null);
                }
                await _userManager.ResetAccessFailedCountAsync(user);
                _auditLogger.LogAccountLifecycle(HttpContext, "PasswordResetCompleted", user.Id, "User", user.Id);
                return RedirectToAction(nameof(ResetPasswordConfirmation));
            }
            AddErrors(result);
            return View(model);
        }

        [HttpGet]
        [AllowAnonymous]
        public IActionResult ResetPasswordConfirmation() {
            return View();
        }


        [HttpGet]
        public IActionResult AccessDenied() {
            return View();
        }

        #region Helpers

        private async Task<ApplicationUser?> FindUserByEmailAsync(string email) {
            var normalizedEmail = _userManager.NormalizeEmail(email);
            if (string.IsNullOrEmpty(normalizedEmail)) {
                return null;
            }
            return await _userManager.Users
                .Where(u => u.NormalizedEmail == normalizedEmail)
                .OrderByDescending(u => u.EmailConfirmed)
                .FirstOrDefaultAsync();
        }

        private async Task<List<IdentityError>> ValidateRegistrationUserAsync(ApplicationUser user, string? password = null) {
            var errors = new List<IdentityError>();
            foreach (var validator in _userManager.UserValidators) {
                var result = await validator.ValidateAsync(_userManager, user);
                if (!result.Succeeded) {
                    // DuplicateEmail はユーザー列挙攻撃防止のため画面エラーには含めない
                    errors.AddRange(result.Errors.Where(e => e.Code != nameof(IdentityErrorDescriber.DuplicateEmail)));
                }
            }
            if (password != null) {
                foreach (var validator in _userManager.PasswordValidators) {
                    var result = await validator.ValidateAsync(_userManager, user, password);
                    if (!result.Succeeded) {
                        errors.AddRange(result.Errors);
                    }
                }
            }
            return errors;
        }

        private async Task SendAlreadyRegisteredEmailAsync(string email) {
            var loginUrl = Url.Action(nameof(Login), "Account", null, Request.Scheme) ?? string.Empty;
            var forgotPasswordUrl = Url.Action(nameof(ForgotPassword), "Account", null, Request.Scheme) ?? string.Empty;
            await _emailSender.SendAlreadyRegisteredNoticeAsync(email, loginUrl, forgotPasswordUrl);
        }

        private void AddErrors(IdentityResult result) {
            foreach (var error in result.Errors) {
                ModelState.AddModelError(string.Empty, error.Description);
            }
        }

        private IActionResult RedirectToLocal(string returnUrl) {
            if (Url.IsLocalUrl(returnUrl)) {
                return Redirect(returnUrl);
            } else {
                return RedirectToAction(nameof(HomeController.Index), "Home");
            }
        }

        private IActionResult ErrorView() {
            return View("Error", new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }

        #endregion
    }
}
