# Developer and Operator Guide

This practical guide is for developers making their first changes to meguri and for people who operate or deploy the application. Use it to understand the workflow and find the relevant files; refer to the existing documentation for setup details and design background.

- Development prerequisites and basic startup instructions: [README.md](../../README.md)
- Design background and product philosophy: [C109 design document](c109-meguri-design.md) (Japanese)
- Production environment setup: [C104 environment setup document](c104-meguri-setup.pdf) (Japanese)

## 1. How to Use This Guide

- **First-time contributors:** Set up your local environment in Chapter 2, then work through Chapters 3–7.
- **Contributors changing a specific feature:** Start with the feature file map in Chapter 4, then review the change workflow in Chapter 5 and the design considerations in Chapter 6.
- **Operators and deployment staff:** Review the configuration notes in Chapter 2 and Chapter 8. For production work, follow the environment-specific runbook and approval process first.

This guide focuses on code changes. It complements, rather than replaces, the README setup instructions and the C109 design background.

## 2. Getting Started

### Prerequisites and Startup

For the required .NET SDK, PostgreSQL, and configuration setup, see [Local Development and Setup in the README](../../README.md#local-development--setup). To run the application from Visual Studio, set the `Meguri` project as the startup project. The Development profile in `Meguri/Properties/launchSettings.json` uses `http://localhost:5000`.

Basic PowerShell commands follow (configure the database connection and application settings first):

```powershell
dotnet restore Meguri.sln
dotnet ef database update --project Meguri
dotnet run --project Meguri
```

To stop the application, press `Ctrl+C` in the terminal where it is running. With the default Kestrel settings in `appsettings.json`, the application uses `http://127.0.0.1:5000`. Check the active environment configuration to confirm the actual URL.

### Configuration and Secrets

- `Meguri/appsettings.json.sample` is a reference for configuration keys. Do not commit real connection details or credentials.
- Store development values in `dotnet user-secrets`, environment variables, or a development settings file excluded from Git. For example: `dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<local database connection string>" --project Meguri`.
- In ASP.NET Core environment variables, replace `:` with `__`, for example `ConnectionStrings__DefaultConnection`.
- Startup requires `ConnectionStrings:DefaultConnection` and the `Identity` configuration. Configure email, image storage, Turnstile, and other integrations as needed for the features you are using.
- Never paste production keys, connection strings, or user information into chat, logs, or pull requests. If credentials may have been exposed, coordinate with an administrator to rotate them.

### Seed and Test Data

When `DatabaseInitialization:Enabled` is enabled, `DbInitializer` seeds initial fandom and tag data. If `SeedTestData` is also enabled, it attempts to add test data. Test data containing images also depends on storage configuration. Use these initialization settings only with an isolated, disposable development database; never enable them on production or shared databases.

`DatabaseInitialization:DeleteAllData` is a destructive setting that deletes data from all tables at startup. Never enable it except on a disposable development database, and disable it immediately after use. Creating or updating the schema is a separate operation handled by EF Core migrations.

### Common Startup Checks

1. Verify the PostgreSQL connection string, including host, port, database name, and user.
2. Confirm that the database is running and that the configured user can connect to it.
3. Check that `dotnet ef database update --project Meguri` completes successfully.
4. Review startup logs for missing configuration or external-service connection errors. Do not substitute empty values for required settings to hide errors.
5. Check whether another process is already using the application port.

## 3. Application Overview

meguri is a single .NET 10 / ASP.NET Core MVC application. A browser URL is matched by the route configuration in `Program.cs` and dispatched to an action on the appropriate controller. The action performs authorization and input validation as needed, uses the DbContext or services to handle the request, and returns HTML by passing a ViewModel to a view. Form submissions are handled by controller actions as well, which redisplay the form, redirect, or return an error response depending on the result.

| Component | Main responsibility | Typical location |
| --- | --- | --- |
| Controller | HTTP actions, authorization, input handling, navigation | `Meguri/Controllers/` |
| ViewModel | Data for page display and form input/output | `Meguri/ViewModels/` |
| Model | Database entities and domain state | `Meguri/Models/` |
| DbContext | EF Core entities, relationships, and indexes | `Meguri/Data/ApplicationDbContext.cs` |
| Service | Shared feature logic and external-service integrations | `Meguri/Services/` |
| View | Razor HTML and partial views | `Meguri/Views/` |
| Static files | Component-based CSS and vanilla JavaScript | `Meguri/wwwroot/` |

`Program.cs` wires together configuration, dependency injection, middleware such as authentication, localization, and rate limiting, the default route, and startup initialization. Middleware ordering and service registration can affect the whole application, so avoid changing them for a page-level change unless necessary.

## 4. Finding Code by Feature

| Feature | Start here | Related views, data, and services |
| --- | --- | --- |
| Posts | `Controllers/PostController.cs` | `Views/Post/`, `ViewModels/Post/`, `Models/Post.cs`, `PostImage.cs`, `PostTag.cs`, `wwwroot/js/meguri/`, `wwwroot/css/meguri/components/post-card.css` |
| Comments | `Controllers/CommentController.cs` | `Views/Comment/`, `Views/Shared/_CommentThread.cshtml`, `ViewModels/Comment/`, `Models/Comment.cs`, `CommentImage.cs`, `wwwroot/js/meguri/comment-reply.js` |
| Fandoms | `Controllers/FandomController.cs` | `Views/Fandom/`, `ViewModels/Fandom/`, `Models/Fandom.cs`, `FandomTranslation.cs`, `FandomUser.cs` |
| Tags and thesaurus | `Controllers/TagController.cs`, `Services/TagService.cs` | `Views/Tag/`, `ViewModels/Tag/`, `Models/Tag.cs`, `TagConcept.cs`, `TagRelationship.cs` |
| Images | `Controllers/ImageController.cs` | `Services/ImageProcessingService.cs`, `R2StorageService.cs`, the `*Image.cs` relationship models, `wwwroot/js/meguri/image-*.js` |
| Messages | `Controllers/MessageController.cs` | `Views/Message/`, `ViewModels/Message/`, `Models/Conversation.cs`, `Message.cs`, `ConversationMember.cs`, `MessageImage.cs` |
| Accounts and authentication | `Controllers/AccountController.cs`, `Controllers/ManageController.cs` | `Views/Account/`, `Views/Manage/`, `Models/ApplicationUser.cs`, `Validation/`, `wwwroot/js/passkey.js` |
| Profiles | `Controllers/ProfileController.cs` | `Views/Profile/`, `ViewModels/Profile/`, `Models/ApplicationUser.cs`, profile image and Markdown handling |
| Reactions | `Controllers/ReactionController.cs` | `Models/Reaction.cs`, `ReactionType.cs`, `Extensions/ReactionTypeExtensions.cs`, `wwwroot/js/meguri/reactions.js` |
| Notifications | `Controllers/ManageController.cs`, `Services/NotificationService.cs` | `Views/Manage/Notifications.cshtml`, `Views/Shared/_Header.cshtml`, `ViewModels/Manage/NotificationsViewModel.cs`, `Models/Notification.cs`, `NotificationType.cs`, `wwwroot/css/meguri/components/notification.css` |

For shared UI used across features, look in `Views/Shared/`; shared display data is in `ViewModels/Shared/`. Shared Japanese and English UI strings are in `Resources/SharedResource.ja.resx` and `SharedResource.en.resx`. CSS is organized by `@layer` and reusable components under `wwwroot/css/meguri/` (`tokens.css`, `base.css`, `layout.css`, `components/*.css`, `utilities.css`); start looking for JavaScript in `wwwroot/js/meguri/`. There is no frontend build step, so edit these static files directly.

**Tracing a request:** Start from a form or link in a view and look for `asp-controller` / `asp-action`. Then follow the controller action to its ViewModel, DbContext or service, view, and related static files. For a page change, check not only the GET display but also successful POSTs, validation errors, and insufficient-permission paths.

## 5. Common Change Workflows

### Changing a Page or Form Field

1. Check the controller action and ViewModel for display values, input values, and validation attributes.
2. Update the corresponding Razor view and shared partials as needed.
3. Validate input on the server; do not rely on client-side assistance alone. Preserve existing authorization, including `[Authorize]` on protected actions, anti-forgery validation on POSTs, and ownership checks.
4. Verify valid input, empty and boundary values, invalid input, signed-out access, and access by users without permission.

### Changing the Database Model

1. Review the entity in `Models/` and the `DbSet` and relationship configuration in `Data/ApplicationDbContext.cs`.
2. Make the model change and create a migration if needed:

   ```powershell
   dotnet ef migrations add DescriptiveMigrationName --project Meguri
   ```

3. Inspect the generated schema changes in `Meguri/Migrations/` for unintended column drops or data loss. If a migration needs manual edits, keep it consistent with the model snapshot.
4. Apply the migration to a development database, test reads and writes with both existing and new data, and consider the rollback plan.

   ```powershell
   dotnet ef database update --project Meguri
   ```

Before applying a migration to production, coordinate with the operations staff on backups, ordering, downtime, and recovery procedures. Do not confuse migrations with the startup setting that deletes all data.

### Changing Japanese or English UI Text

For shared UI text, update the same key in `Resources/SharedResource.ja.resx` and `Resources/SharedResource.en.resx`. Adding a key to only one file can leave the text missing when the language is switched. Follow existing patterns for page-specific text, and search for resource usage before hard-coding display strings.

### Changing CSS or JavaScript

Prefer reusing shared component classes (`.panel`, `.panel-title`, `.panel-body`, `.stack`, `.form-field`, etc.), and when CSS edits are needed, determine which layer or component file under `wwwroot/css/meguri/` owns the responsibility. Check related UI behavior across mobile and PC viewports, basic operation with and without JavaScript, image attachment and reordering, and Markdown preview. Files under `wwwroot/lib/` are vendor assets; put meguri-specific code in `wwwroot/js/meguri/` or `wwwroot/css/meguri/` instead. ES modules under `wwwroot/js/` are automatically mapped to content-hashed URLs (`?v=...`) via the `<script type="importmap">` emitted in `Views/Shared/_Head.cshtml` (`Helpers/JsImportMapHelper.cs`).

### Changing Images, Markdown, or External Integrations

Trace image upload, processing, and R2 storage through `ImageController` and the `IImageProcessingService` / `IR2StorageService` implementations. `IMarkdownService` handles Markdown conversion and HTML sanitization. Do not trust user input as raw HTML; confirm where storage, rendering, and image-reference permissions are enforced. Inject external-service credentials through configuration and never write them to source code or logs.

## 6. Design and Behavior to Preserve

- **Visibility and content zoning:** Keep post and profile visibility settings and R-18 / R-18G display settings consistent across lists, detail pages, image delivery, and image references in Markdown. Check existing exceptions for owners and administrators.
- **Authentication and authorization:** Hiding a button in the UI is not access control. Enforce `[Authorize]`, ownership and conversation-membership checks, and posting-fandom membership requirements on the server in the relevant controller actions.
- **Image delivery:** Images follow the visibility and access rules of their attachments or profile. Do not change the system so that anyone who knows an image URL can view it.
- **Tags:** `TagConcept` represents a concept (with an optional disambiguation `Description`), `Tag` represents a language-specific label unique per `(TagConceptId, NormalizedText)`, and `TagRelationship` represents a relation between concepts. Review existing `TagService` and `TagController` behavior so homograph selection/creation and synonym grouping continue to work properly.
- **Fandoms:** `Fandom` has a parent-child hierarchy, while `FandomTranslation` stores localized names. Consider cycles and deletion in the hierarchy, memberships, and post references.
- **User experience:** Review the [C109 design document](c109-meguri-design.md) for the reasoning behind choices such as avoiding competition over metrics and letting users choose what they see.

## 7. Validation and Submitting Changes

Build the solution, run the automated test suite (`Meguri.Tests`), and perform local checks appropriate to the change:

```powershell
dotnet build Meguri.sln
dotnet test Meguri.sln
```

Do not treat passing automated tests alone as sufficient verification for UI or workflow changes: exercise the affected pages and permission boundaries locally as well, and add unit tests to `Meguri.Tests` when introducing or modifying behavior.

Minimum checks:

- The changed page renders and valid input is saved and displayed as expected.
- Validation errors, signed-out access, insufficient permissions, and visibility differences produce the appropriate results.
- For database changes, verify existing and new data after applying the migration.
- For text changes, check both Japanese and English.
- For image or Markdown changes, verify visibility controls with users who have different permissions.
- The diff contains no secrets, local settings, or unintended generated files.

In the pull request, describe the purpose, changes, whether a database migration is included, and the cases checked manually; include screenshots where useful. Call out anything not verified and any operational impact.

## 8. Operations and Deployment

### Architecture and Production Configuration

The application runs on Kestrel. The expected setup may include a reverse proxy such as Apache2 or Nginx, PostgreSQL, Cloudflare R2 for images, SMTP for email, and Turnstile if enabled. For the specific host setup, consult the [C104 environment setup document](c104-meguri-setup.pdf) and the runbook for the target environment.

Manage production connection strings and R2, SMTP, and Turnstile secrets using the host's secure configuration mechanism. Set `ForwardedHeaders:KnownProxies` to only the proxies that are actually trusted. Do not trust untrusted forwarded headers or trust every proxy just to relax restrictions. Configure `DataProtection:KeysDirectory` to a persistent directory restricted to the service account so authentication cookies and antiforgery tokens survive restarts and deployments, and configure `Moderation:AdminUserNames` to provision `Admin` role accounts.

### Deployment and Database Changes

[`Meguri/publish.sh`](../publish.sh) is an **environment-specific example** that builds with `dotnet publish` before stopping the systemd service, backs up the previous directory as `.prev`, deploys the new build, restarts the service, and verifies `/healthz`. Because it contains fixed service names and paths, have the responsible staff verify the target environment, paths, service name, permissions, backups, and recovery procedure before aligning it with the approved release process.

The sitemap and robots.txt are served as static files. Rather than generating the sitemap per request, when `Sitemap:GenerateOnStartup` in `appsettings.json` is set to `true` (default `false`), `Meguri/Services/SitemapGenerator.cs` runs during application startup (right after `DbInitializer.InitializeAsync`), queries public unrestricted posts and valid public profiles from the database, and atomically replaces `wwwroot/sitemap.xml` via a temporary file in the same directory. The base URL comes from `Site:BaseUrl` and defaults to `https://meguri.fans` when omitted. If the domain changes, update both `Site:BaseUrl` and the Sitemap URL in `Meguri/wwwroot/robots.txt`. If generation fails or would exceed the 50,000 URL limit, the error is logged without blocking application startup.

Database schema changes are an operational task separate from copying application files. Review the migration and compatibility, confirm backups and recoverability, and agree on timing before applying it using the approved procedure for each environment. For backup and recovery steps not covered by the C104 document or script, follow the official infrastructure runbook.

### Logging and Audit Trail (Debian 12 Operations)

- **Kestrel structured logs (`journald`):** Outside `Development`, Kestrel writes single-line UTC JSON logs (`AddJsonConsole` with `IncludeScopes = true`), and `appsettings.Production.json` filters framework and EF Core SQL chatter to `Warning` and above. Every response includes an `X-Trace-Id` header matching the error page `RequestId` and Apache2 access logs.
- **Audit logs (`Meguri.Audit` / JSONL):** `IAuditLogger` (`Meguri/Services/AuditLogger.cs`) records authentication successes and failures (`1001` / `1002`), account lifecycle changes (`1003`), content mutations across posts, comments, messages, images, and fandoms (`2001`), reports and moderation actions (`3001`), rate-limit rejections (`4001`, throttled per policy and client IP), and suspended/withdrawn session revocations (`4002`). When `AuditLogging:Directory` (for example `/var/log/meguri`) is configured, it also writes daily UTC `audit-YYYYMMDD.jsonl` files outside the deploy directory and automatically prunes `audit-*` files older than `RetentionDays` (default 90 days).
- **Client source port and proxy trust boundary:** To support sender-information disclosure under CGNAT, `X-Client-Port` is accepted only when the TCP peer matches `ForwardedHeaders:KnownProxies`; untrusted client-supplied `X-Client-Port` headers are ignored.
- **No-PII logging rule:** Never log passwords, verification codes, email addresses, query-string tokens, or post/message/report body text—record only `UserId` and entity IDs.
- **Debian 12 configuration templates:** Reference templates for `systemd`, `journald`, `Apache2`, `logrotate`, and `PostgreSQL` live under [`Meguri/Deploy/debian12/`](../Deploy/debian12/).

### Health Checks and Initial Incident Response

1. Check the deployed version, service status, listening port, `/healthz` endpoint (database connectivity check), and response from the reverse proxy.
2. If the service fails to start, investigate missing or malformed settings, database connectivity, file permissions, and port conflicts.
3. The systemd service name used in the `publish.sh` example is `kestrel-meguri-fans.service`. Confirm that the deployed environment uses the same name before checking status or recent logs:

   ```sh
   systemctl status kestrel-meguri-fans.service
   journalctl -u kestrel-meguri-fans.service -n 100 --no-pager
   journalctl -u kestrel-meguri-fans.service -p warning --since "1 hour ago" --no-pager
   ```

4. Correlate application, audit JSONL (`/var/log/meguri/audit-YYYYMMDD.jsonl`), database, and proxy logs using timestamps and `X-Trace-Id` (`RequestId`). Mask secrets and personal information before sharing logs.
5. If an incident affects the database, authentication, or image storage, or could cause data loss, do not independently delete data, reinitialize, or repeatedly retry. Contact the operations lead.

## 9. Glossary and References

- **Fandom:** A parent-child category representing a place for posts and interaction.
- **TagConcept:** A concept that groups tag labels in different languages with the same meaning. Distinct concepts may share the same surface text (homographs) and carry an optional disambiguation `Description`.
- **Tag:** A specific text label and language notation belonging to a tag concept.
- **Content zoning:** Controlling content visibility according to age, display preferences, and access scope.
- [Local development and feature overview](../../README.md)
- [C109 design philosophy](c109-meguri-design.md) (Japanese)
- [C104 production environment setup](c104-meguri-setup.pdf) (Japanese)
- [Sample configuration](../appsettings.json.sample)
- [Deployment example](../publish.sh)
- [Debian 12 logging & ops templates](../Deploy/debian12/)
