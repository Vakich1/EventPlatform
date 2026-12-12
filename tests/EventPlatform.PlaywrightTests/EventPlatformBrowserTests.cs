using Microsoft.Playwright;

namespace EventPlatform.PlaywrightTests;

public sealed class EventPlatformBrowserTests : IAsyncLifetime
{
    private const string SeedEvent = "Tech Conference 2026";
    private const string SeedEmail = "test@test.com";
    private const string SeedPassword = "Test123!";
    private readonly Uri _baseUrl = new(Environment.GetEnvironmentVariable("EVENTPLATFORM_E2E_URL") ?? "http://localhost:3000");
    private IPlaywright _playwright = null!;
    private IBrowser _browser = null!;
    private IPage _page = null!;

    public async Task InitializeAsync()
    {
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = Environment.GetEnvironmentVariable("EVENTPLATFORM_E2E_HEADED") != "1"
        });
        var context = await _browser.NewContextAsync(new BrowserNewContextOptions { ViewportSize = new ViewportSize { Width = 1440, Height = 1000 } });
        _page = await context.NewPageAsync();
    }

    public async Task DisposeAsync()
    {
        await _browser.CloseAsync();
        _playwright.Dispose();
    }

    [Fact]
    public Task InvalidLoginFormShowsBothValidationMessages() => Run("01-login-validation", async () =>
    {
        await Open("/auth/login");
        await SetField("email", "invalid-email");
        await Click("form button[type=submit]");

        await VisibleText("[role=alert]", "Введите корректный email");
        await VisibleText("[role=alert]", "Введите пароль");
        Assert.Equal("/auth/login", new Uri(_page.Url).AbsolutePath);
    });

    [Fact]
    public Task WrongPasswordShowsServerRejection() => Run("02-invalid-password", async () =>
    {
        await Open("/auth/login");
        await SubmitLogin(SeedEmail, "Incorrect123!");

        await VisibleText("[role=alert]", "Неверный email или пароль.");
        Assert.Equal("/auth/login", new Uri(_page.Url).AbsolutePath);
    });

    [Fact]
    public Task SignInLoadsProfileAndSignOutProtectsItAgain() => Run("03-login-logout", async () =>
    {
        await Open("/auth/login");
        await SubmitLogin(SeedEmail, SeedPassword);
        await WaitForPath("/");
        await Open("/dashboard/profile");
        await VisibleText("main p", SeedEmail);
        await VisibleText("main h2", "Test User");
        await SaveScreenshot("03-authenticated-profile");

        await Click("nav button[aria-haspopup=menu]", "Test User");
        await Click("button[role=menuitem]", "Выйти");
        await WaitForPath("/");
        await Open("/dashboard/profile");

        await WaitForPath("/auth/login");
        await VisibleText("main h1", "Вход");
    });

    [Fact]
    public Task GuestIsRedirectedFromDashboardToLogin() => Run("04-guest-redirect", async () =>
    {
        await Open("/dashboard");

        await WaitForPath("/auth/login");
        await VisibleText("main h1", "Вход");
    });

    [Fact]
    public Task SearchFindsSeedEventAndOpensPublicDetails() => Run("05-event-details", async () =>
    {
        await OpenSeedEvent();

        await VisibleText("main h1", SeedEvent);
        await VisibleText("main aside", "Войдите, чтобы записаться");
        await VisibleText("main aside", "Standard");
    });

    [Fact]
    public Task EmptySearchCanBeResetToRestoreCatalogue() => Run("06-search-reset", async () =>
    {
        await Open("/");
        await Search("missing-event-" + Guid.NewGuid().ToString("N"));
        await VisibleText("main [role=status] h3", "ничего нет");
        await SaveScreenshot("06-empty-search");
        await Click("button", "Сбросить поиск");

        await VisibleText("main article h3", SeedEvent);
        Assert.Equal(0, await _page.Locator("button").Filter(new() { HasTextString = "Сбросить поиск" }).CountAsync());
    });

    [Fact]
    public Task NewAttendeeCanSeeProfileButCannotOpenAdmin() => Run("07-user-admin-denied", async () =>
    {
        var email = await RegisterAttendee();
        await Open("/dashboard/profile");
        await VisibleText("main p", email);
        await SaveScreenshot("07-registered-attendee");
        await Open("/admin");

        await WaitForPath("/access-denied");
        await VisibleText("main h1", "Доступ ограничен");
    });

    [Fact]
    public Task FreeTicketAppearsInAttendeeDashboard() => Run("08-free-ticket", async () =>
    {
        await RegisterAttendee();
        await OpenSeedEvent();
        await Click("aside button", "Записаться");
        await VisibleText("main [role=status]", "Билет оформлен");
        await SaveScreenshot("08-ticket-confirmation");
        await Click("main aside [role=status] a[href='/dashboard']");

        await WaitForPath("/dashboard");
        await VisibleText("main", SeedEvent);
    });

    private Task Open(string path) => _page.GotoAsync(new Uri(_baseUrl, path).ToString());

    private Task WaitForPath(string path) =>
        _page.WaitForURLAsync(url => new Uri(url).AbsolutePath == path);

    private Task SetField(string id, string value) => _page.Locator($"#{id}").FillAsync(value);

    private async Task SubmitLogin(string email, string password)
    {
        await SetField("email", email);
        await SetField("password", password);
        await Click("form button[type=submit]");
    }

    private async Task<string> RegisterAttendee()
    {
        var email = $"lr3-{Guid.NewGuid():N}@example.com";
        await Open("/auth/register");
        await SetField("firstName", "Playwright");
        await SetField("lastName", "Attendee");
        await SetField("email", email);
        await SetField("password", "Lab3-Test123!");
        await SetField("confirmPassword", "Lab3-Test123!");
        await Click("form button[type=submit]");
        await WaitForPath("/");
        return email;
    }

    private async Task Search(string title)
    {
        await _page.Locator("form[role=search] input[type=search]").FillAsync(title);
        await Click("form[role=search] button[type=submit]");
    }

    private async Task OpenSeedEvent()
    {
        await Open("/");
        await Search(SeedEvent);
        await Click("main a[href^='/events/'] article h3", SeedEvent);
        await VisibleText("main h1", SeedEvent);
    }

    private Task Click(string selector, string? text = null)
    {
        var locator = _page.Locator(selector);
        if (text is not null)
            locator = locator.Filter(new() { HasTextString = text });
        return locator.First.ClickAsync();
    }

    private Task VisibleText(string selector, string text) =>
        _page.Locator(selector).Filter(new() { HasTextString = text }).First.WaitForAsync();

    private async Task Run(string name, Func<Task> test)
    {
        try
        {
            await test();
            await SaveScreenshot(name);
        }
        catch
        {
            try
            {
                await SaveScreenshot(name + "-failed");
            }
            catch (Exception error) when (error is PlaywrightException or IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    private async Task SaveScreenshot(string name)
    {
        var directory = Environment.GetEnvironmentVariable("EVENTPLATFORM_E2E_SCREENSHOTS");
        if (string.IsNullOrWhiteSpace(directory))
            return;

        Directory.CreateDirectory(directory);
        await _page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(directory, name + ".png") });
    }
}
