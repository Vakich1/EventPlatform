# EventPlatform

A full-stack event management platform built with ASP.NET Core 10 and Next.js 14.

## Features

- **Event Management** — Create, edit, publish and cancel events
- **Ticket System** — Multiple ticket types per event, free and paid
- **Registration** — Register for events, receive QR-code ticket via email
- **Payments** — Stripe integration for paid tickets
- **Check-in** — Scan QR-code at the entrance to check in attendees
- **Authentication** — JWT + Refresh Tokens, TOTP 2FA, Google sign-in

## Tech Stack

### Backend
- ASP.NET Core 10 — Minimal API
- Clean Architecture + CQRS (MediatR)
- Entity Framework Core + PostgreSQL
- JWT Authentication
- Stripe Payments
- MailKit for emails
- QRCoder for QR-code generation
- Docker

### Frontend
- Next.js 14 + TypeScript
- Tailwind CSS
- React Hook Form + Zod
- Axios

## Getting Started

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Node.js 18+](https://nodejs.org)
- [Docker Desktop](https://www.docker.com/products/docker-desktop)

### Running locally

**1. Clone the repository**
```bash
git clone https://github.com/Vakich1/EventPlatform.git
cd EventPlatform
```

**2. Start infrastructure**
```bash
docker-compose up -d
```

**3. Configure secrets**

Create `src/EventPlatform.API/appsettings.Development.json`:
```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Host=localhost;Port=5432;Database=eventplatform;Username=postgres;Password=postgres"
  },
  "JwtSettings": {
    "Secret": "your-secret-key-at-least-32-characters",
    "Issuer": "EventPlatform",
    "Audience": "EventPlatform",
    "ExpiresInMinutes": 60,
    "RefreshTokenExpiresInDays": 7
  },
  "StripeSettings": {
    "SecretKey": "sk_test_your_stripe_key",
    "WebhookSecret": "whsec_your_webhook_secret"
  },
  "EmailSettings": {
    "SmtpHost": "sandbox.smtp.mailtrap.io",
    "SmtpPort": "587",
    "SenderName": "Event Platform",
    "SenderEmail": "your@email.com",
    "Username": "your_mailtrap_username",
    "Password": "your_mailtrap_password"
  }
}
```

**4. Run database migrations**
```bash
cd src/EventPlatform.API
dotnet ef database update --project ../EventPlatform.Infrastructure
```

**5. Start the backend**
```bash
dotnet run --project src/EventPlatform.API
```

**6. Start the frontend**
```bash
cd frontend
npm install
npm run dev
```

**7. (Optional) Google sign-in**

Create an OAuth 2.0 Web Client ID in Google Cloud Console and set it once on the API:

- local: `GoogleSettings:ClientId` in `src/EventPlatform.API/appsettings.json` (or Development)
- docker: `GoogleSettings__ClientId` / env `GOOGLE_CLIENT_ID` in compose

The frontend reads it from `GET /api/auth/google/config`.  
Authorized JavaScript origins: `http://localhost:3000`

**8. Open the app**

- Frontend: http://localhost:3000
- Swagger: http://localhost:5220/swagger (always available; root `/` redirects there)
- 2FA settings: http://localhost:3000/dashboard/security

## Architecture

The backend follows **Clean Architecture** with **CQRS** pattern:

```
EventPlatform.Domain         # Entities, business logic, domain exceptions
EventPlatform.Application    # CQRS Commands/Queries, interfaces, validators
EventPlatform.Infrastructure # EF Core, external services (Stripe, Email, QR)
EventPlatform.API            # Minimal API endpoints, middleware
```

## Running Tests

From the repository root, start Docker Desktop and run the full unit, coverage and browser suite with one command.

macOS/Linux:

```bash
bash tests/run-lr3.sh
```

Windows (PowerShell 7):

```powershell
pwsh -File .\tests\run-lr3.ps1
```

Both scripts start a disposable PostgreSQL and Redis stack, run the API and frontend, then stop them after testing. Install the .NET 10 SDK or newer, Node.js 20.9 or newer, Docker Desktop, PowerShell 7 and Python 3 first. Git Bash is not required on Windows.

To run only the unit tests:

```bash
DOTNET_ROLL_FORWARD=Major dotnet test tests/EventPlatform.UnitTests/EventPlatform.UnitTests.csproj
```

On Windows, use `$env:DOTNET_ROLL_FORWARD='Major'; dotnet test tests/EventPlatform.UnitTests/EventPlatform.UnitTests.csproj` in PowerShell.

Playwright downloads its Chromium browser on the first run. Set `EVENTPLATFORM_E2E_HEADED=1` to run the browser tests in a visible Chromium window. The API and frontend run on the host. Ports 33000 and 35220 must be free, or
set `EVENTPLATFORM_LR3_FRONTEND_PORT` and `EVENTPLATFORM_LR3_API_PORT`.
The runner starts PostgreSQL and Redis in a separate Compose project on
automatically assigned loopback ports and removes the test database on exit.

The runner saves xUnit and Playwright TRX files, Cobertura coverage and browser
screenshots under `TestResults/lr3-*`. The 85% check applies to combined
line coverage for the Domain and Application assemblies exercised by the unit
suite. Playwright runs independently of the coverage result.

To run only Playwright against an already running disposable lab stack with the
seeded users and events, install Chromium once and run:

```bash
dotnet build tests/EventPlatform.PlaywrightTests/EventPlatform.PlaywrightTests.csproj
pwsh tests/EventPlatform.PlaywrightTests/bin/Debug/net10.0/playwright.ps1 install chromium
EVENTPLATFORM_E2E_URL=http://localhost:3000 \
  dotnet test tests/EventPlatform.PlaywrightTests/EventPlatform.PlaywrightTests.csproj
```
