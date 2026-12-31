using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using System;
using System.Threading.Tasks;
using Meguri.Models;

namespace Meguri.Services;

public interface IAppEmailSender : IEmailSender<ApplicationUser> {
    Task SendAlreadyRegisteredNoticeAsync(string email, string loginLink, string forgotPasswordLink);
    Task SendEmailChangeConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink);
    Task SendBackupReadyAsync(ApplicationUser user, string backupPageUrl, DateTime expiresAt, bool isTruncated = false);
}

// .NET 標準の IEmailSender<TUser> インターフェースを実装
public class EmailSender : IAppEmailSender {

    private readonly ILogger _logger;
    private readonly IStringLocalizer<SharedResource> _localizer;

    public EmailSender(
        IOptions<SMTPServerConf> optionsAccessor,
        ILogger<EmailSender> logger,
        IStringLocalizer<SharedResource> localizer
    ) {
        Options = optionsAccessor.Value;
        _logger = logger;
        _localizer = localizer;
    }

    public SMTPServerConf Options { get; }

    public async Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) {
        var textMessage = string.Format(_localizer["Email_ConfirmAccount_Body"].Value, confirmationLink);
        await ExecuteCoreAsync(_localizer["Email_ConfirmAccount_Subject"].Value, textMessage, email, "ConfirmAccount", user?.Id);
    }

    public async Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) {
        var textMessage = string.Format(_localizer["Email_ResetPassword_Body"].Value, resetLink);
        await ExecuteCoreAsync(_localizer["Email_ResetPassword_Subject"].Value, textMessage, email, "ResetPassword", user?.Id);
    }

    public async Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) {
        var textMessage = string.Format(_localizer["Email_ResetPasswordCode_Body"].Value, resetCode);
        await ExecuteCoreAsync(_localizer["Email_ResetPasswordCode_Subject"].Value, textMessage, email, "ResetPasswordCode", user?.Id);
    }

    public async Task SendAlreadyRegisteredNoticeAsync(string email, string loginLink, string forgotPasswordLink) {
        var textMessage = string.Format(_localizer["Email_AlreadyRegistered_Body"].Value, loginLink, forgotPasswordLink);
        await ExecuteCoreAsync(_localizer["Email_AlreadyRegistered_Subject"].Value, textMessage, email, "AlreadyRegisteredNotice", null);
    }

    public async Task SendEmailChangeConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) {
        var textMessage = string.Format(_localizer["Email_ChangeEmail_Body"].Value, confirmationLink);
        await ExecuteCoreAsync(_localizer["Email_ChangeEmail_Subject"].Value, textMessage, email, "ChangeEmail", user?.Id);
    }

    public async Task SendBackupReadyAsync(ApplicationUser user, string backupPageUrl, DateTime expiresAt, bool isTruncated = false) {
        if (string.IsNullOrWhiteSpace(user.Email)) {
            _logger.LogWarning("Cannot send backup ready email because user '{UserId}' has no email address.", user.Id);
            return;
        }

        var expiresText = expiresAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'");
        var truncatedNote = isTruncated ? _localizer["Email_BackupReady_TruncatedNote"].Value : string.Empty;
        var textMessage = string.Format(
            _localizer["Email_BackupReady_Body"].Value,
            backupPageUrl,
            expiresText,
            truncatedNote);
        await ExecuteCoreAsync(_localizer["Email_BackupReady_Subject"].Value, textMessage, user.Email, "BackupReady", user.Id);
    }

    public Task Execute(string subject, string message, string toEmail) =>
        ExecuteCoreAsync(subject, message, toEmail, "General", null);

    private async Task ExecuteCoreAsync(string subject, string message, string toEmail, string emailPurpose, string? userId) {
        var mimeMessage = new MimeMessage();
        mimeMessage.From.Add(new MailboxAddress(
            Options.FromName, Options.Account)
        );
        mimeMessage.To.Add(new MailboxAddress(toEmail, toEmail));
        mimeMessage.Subject = subject;

        // プレーンテキスト形式で本文を設定
        mimeMessage.Body = new TextPart("plain") {
            Text = message
        };

        var resolvedUserId = string.IsNullOrWhiteSpace(userId) ? "anonymous" : userId;
        try {
            await SendMimeMessageAsync(mimeMessage);
        } catch (Exception ex) {
            _logger.LogError(
                ex,
                "Failed to send email (Purpose={EmailPurpose}, UserId={UserId}).",
                emailPurpose,
                resolvedUserId);
            return;
        }

        _logger.LogInformation(
            "Email sent successfully (Purpose={EmailPurpose}, UserId={UserId}).",
            emailPurpose,
            resolvedUserId);
    }

    protected virtual async Task SendMimeMessageAsync(MimeMessage mimeMessage) {
        using var client = new SmtpClient();
        client.LocalDomain = Options.LocalDomain;
        await client.ConnectAsync(
            Options.HostName, Options.Port, SecureSocketOptions.SslOnConnect
        );

        // 認証方式を PLAIN または LOGIN にする。
        client.AuthenticationMechanisms.Clear();
        client.AuthenticationMechanisms.Add("PLAIN");
        client.AuthenticationMechanisms.Add("LOGIN");

        await client.AuthenticateAsync(
            Options.Account, Options.Password
        );
        await client.SendAsync(mimeMessage);
        await client.DisconnectAsync(true);
    }
}
