# meguri

This is the source code repository for **[meguri](https://meguri.fans/)**, a doujinshi- and hobby-friendly social networking service where "passions circulate" (*suki ga meguru*).  
Built on .NET 10 / ASP.NET Core MVC, it is designed with a focus on simplicity—running as a single self-contained application—and ease of solo development and operation.

<p align="center">
  <img src="Meguri/Docs/images/fig1-1-home.png" alt="meguri home screen" width="40%">
</p>
<!-- 
![meguri home screen](Meguri/Docs/images/fig1-1-home.png)
-->

## Concept

1. **Zoning Over Censorship** — Designed so users can choose what they want to see while staying protected from content they do not want to encounter.
2. **All-Genre Friendly** — Share the same passions in one place without splitting communities by medium (illustrations, manga, novels, short posts, etc.).
3. **Interaction Over Metrics** — Rather than fueling competition over follower or like counts, the platform values calm interactions and participation through viewing, reading, and discussing.

---

## Key Features

- **Fandoms (Kaiwai)**
  - Hierarchical tree structure with parent-child relationships, browsable via breadcrumbs and a Finder-style UI.
  - Offers broad entry points beyond creative works, including anime, games, music, IT, cars, and casual chat.
- **Tags & Thesaurus**
  - A thesaurus architecture separating **Concepts**, **Tags** (localized notations per language), and **Concept Relations** (broader, narrower, and related terms).
  - Absorbs spelling variations and Japanese/English differences, and provides disambiguation pages for homonyms.
- **Posts, Comments & Reactions**
  - Flexible posting supporting title-only, body-only, or image-only posts (up to 16 images per post).
  - **Opt-in Markdown Support** (available in posts, comments, messages, and bios; includes an editor toolbar, live preview, uploaded image picker, and server-side HTML sanitization).
  - Sequential comment numbering (`>>1`, `>>2`, ...), threaded tree replies, and image attachments in comments.
  - 7 non-hostile reaction types without strong negative options (`Like`, `Emotional`, `Bravo`, `Impressed`, `Seen`, `Thinking`, `Lol`).
- **Direct Messages**
  - 1-on-1 and group direct messaging with image attachment and Markdown support.
- **Zoning & Visibility Controls**
  - R-18 / R-18G display controls based on date-of-birth age verification and explicit opt-in (hidden by default).
  - Per-post visibility toggles ("Public / Fandom-only") and private-by-default profile settings.
- **Image Processing & Delivery**
  - File header validation and automatic WebP conversion/compression via `SkiaSharp` (targeting ~250 KB).
  - Binary storage on Cloudflare R2, served through the application (`/Image/File/{id}`) with zoning enforcement and cache control.
- **Custom Authentication & Security**
  - Authentication powered by ASP.NET Core Identity (passkeys recommended, 12–128 character passphrase-oriented password policy, and authenticator-app 2FA). External login is disabled.
  - Usernames contain 1–15 ASCII letters, digits, or underscores; profile route names are reserved. Profiles use `/Profile/{username}`; `/Profile/Details/{username}` remains supported. A username change does not preserve the old URL, which may point to another user if the name is reused.
  - Before adding a `Profile` route, review the reserved names in `UserNamePolicy` and check its effect on existing usernames and URLs.
  - Bot protection with Cloudflare Turnstile, endpoint-specific rate limiting (general access, password login, passkey authentication), and account enumeration mitigation.
- **Multilingual Support**
  - Japanese / English UI language switching via `.resx` resource files.

---

## Tech Stack

| Area | Technology / Library |
| --- | --- |
| Framework | .NET 10 / ASP.NET Core MVC |
| Authentication | ASP.NET Core Identity (Passkey / 2FA support) |
| Database | PostgreSQL (Entity Framework Core / `Npgsql.EntityFrameworkCore.PostgreSQL`) |
| Frontend | Razor Views / Vanilla JavaScript / Vanilla CSS (no build tools required) |
| Object Storage | Cloudflare R2 (`AWSSDK.S3`) |
| Image Processing | `SkiaSharp` |
| Markdown / Sanitization | `Markdig` / `HtmlSanitizer` |
| Email Delivery | `MailKit` (SMTP / plain-text email) |
| Bot Protection | Cloudflare Turnstile |

---

## Directory Structure

```text
megurimvc/
├── Meguri.sln                  # Solution file
└── Meguri/
    ├── Controllers/            # Controllers for each feature and page
    ├── Models/                 # Entity models (User, Fandom, Post, Comment, TagConcept, etc.)
    ├── ViewModels/             # ViewModels for form inputs and display
    ├── Services/               # Image processing, R2 integration, Markdown, tags, email, Turnstile
    ├── Validation/             # Custom password validators
    ├── Resources/              # Japanese and English resource files (.resx)
    ├── Data/                   # DbContext and initial data seeders (DbInitializer, TestDataSeeder)
    ├── Migrations/             # EF Core migrations
    ├── Views/                  # Razor views and partial views
    ├── wwwroot/                # Static assets (Vanilla CSS / JS / SVG icons)
    ├── Docs/                   # Design philosophy documents, etc. (C104 / C109)
    ├── appsettings.json.sample # Sample configuration file
    └── publish.sh              # Example deployment script for production (systemd + Kestrel)
```

---

## Local Development & Setup

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- PostgreSQL
- *(Optional)* Cloudflare R2 bucket (if using image upload features)
- *(Optional)* SMTP server (if using email confirmation and password reset)
- *(Optional)* Cloudflare Turnstile (if enabling CAPTCHA)

### Steps

1. **Clone the repository**

   ```sh
   git clone https://github.com/megurikuru/megurimvc.git
   cd megurimvc
   ```

2. **Create the configuration file**

   Copy `Meguri/appsettings.json.sample` to `Meguri/appsettings.json` (or use `Meguri/appsettings.Development.json` / `dotnet user-secrets` for local development) and configure it for your environment.

   ```sh
   cp Meguri/appsettings.json.sample Meguri/appsettings.json
   ```

   At a minimum, review and configure the following settings:
   - `ConnectionStrings:DefaultConnection`: PostgreSQL connection string
   - `Identity`: Password requirements and lockout settings (included in the sample)
   - `R2Storage`: Cloudflare R2 credentials if testing image uploads
   - `Turnstile:Enabled`: Set to `false` if not needed for local testing

3. **Apply database migrations**

   ```sh
   dotnet ef database update --project Meguri
   ```

   > **Note:** To populate initial data (fandoms, tags, etc.) or test users and posts, set `DatabaseInitialization:Enabled` and `DatabaseInitialization:SeedTestData` to `true` in `appsettings.json` before starting the app (test user passwords are documented in comments inside `appsettings.json.sample`).

4. **Run the application**

   ```sh
   dotnet run --project Meguri
   ```

   With the default configuration (`Kestrel:Endpoints:MyHttpEndpoint:Url`), the server listens on `http://127.0.0.1:5000`.

---

## Deployment & Documentation

- **Developer & Operator Guide**: The practical guide to code changes, local validation, and operations is available in [English](Meguri/Docs/developer-guide.en.md) and [Japanese](Meguri/Docs/developer-guide.ja.md).
- **Deployment Example**: Designed to run as a Kestrel service behind a reverse proxy such as Apache2 or Nginx on Debian. See [`Meguri/publish.sh`](Meguri/publish.sh) for an example update workflow.
- **Design Documentation**: For details on the development background and design philosophy, see [`Meguri/Docs/c109-meguri-design.md`](Meguri/Docs/c109-meguri-design.md) *(in Japanese)*.
- **Environment Setup Documentation**: For setting up a production environment on AWS EC2 Debian 12, see [`Meguri/Docs/c104-meguri-setup.pdf`](Meguri/Docs/c104-meguri-setup.pdf) *(in Japanese)*.