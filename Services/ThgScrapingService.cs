using Microsoft.Playwright;
using ToolboxPortal.Models;
using System.Text.Json;
using System.Globalization;
using System.Text;

namespace ToolboxPortal.Services;

public class ThgScrapingService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<ThgScrapingService> _logger;

    public ThgScrapingService(
        IConfiguration configuration,
        ILogger<ThgScrapingService> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public string NormalizeName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        value = value.Trim().ToLowerInvariant();

        var normalized = value.Normalize(NormalizationForm.FormD);

        var builder = new StringBuilder();

        foreach (var c in normalized)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);

            if (category != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(c);
            }
        }

        return builder
            .ToString()
            .Normalize(NormalizationForm.FormC)
            .Replace("ß", "ss")
            .Replace("  ", " ")
            .Trim();
    }

    public async Task<List<ThgReferralEntry>> GetReferralEntriesAsync()
    {
        var loginUrl = _configuration["ThgScraping:LoginUrl"];
        var referralUrl = _configuration["ThgScraping:ReferralUrl"];
        var username = _configuration["ThgScraping:Username"];
        var password = _configuration["ThgScraping:Password"];
        var headless = bool.Parse(_configuration["ThgScraping:Headless"] ?? "true");

        if (string.IsNullOrWhiteSpace(loginUrl))
            throw new InvalidOperationException("LoginUrl ist nicht konfiguriert.");

        if (string.IsNullOrWhiteSpace(referralUrl))
            throw new InvalidOperationException("ReferralUrl ist nicht konfiguriert.");

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("Benutzername oder Passwort ist nicht konfiguriert.");

        using var playwright = await Playwright.CreateAsync();

        await using var browser = await playwright.Chromium.LaunchAsync(
            new BrowserTypeLaunchOptions
            {
                Headless = headless
            });

        var page = await browser.NewPageAsync();

        await page.GotoAsync(loginUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle,
            Timeout = 60000
        });

        await AcceptCookiesIfVisible(page);

        var contentBeforeLogin = await page.ContentAsync();

        if (ContainsSecurityChallenge(contentBeforeLogin))
            throw new InvalidOperationException(await DescribeChallengeAsync(
                page, contentBeforeLogin, "Vor Login", captureScreenshot: false));

        await page.FillAsync("[data-testid='loginEmail']", username);
        await page.FillAsync("#password", password);
        await page.ClickAsync("button[type='submit']");

        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await page.WaitForTimeoutAsync(6000);

        var contentAfterLogin = await page.ContentAsync();

        if (ContainsSecurityChallenge(contentAfterLogin))
            throw new InvalidOperationException(await DescribeChallengeAsync(
                page, contentAfterLogin, "Nach Login", captureScreenshot: false));

        if (page.Url.Contains("login", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Login fehlgeschlagen oder weiterhin auf Login-Seite.");

        await page.GotoAsync(referralUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle,
            Timeout = 60000
        });

        await page.WaitForTimeoutAsync(3000);

        var referralContent = await page.ContentAsync();

        if (ContainsSecurityChallenge(referralContent))
            throw new InvalidOperationException(await DescribeChallengeAsync(
                page, referralContent, "Referral-Seite", captureScreenshot: false));


        var entriesJson = await page.EvaluateAsync<string>(
    """
    () => {
        const result = [];

        const rows = Array.from(document.querySelectorAll('tbody tr'));

        for (const row of rows) {
            const cells = Array.from(row.querySelectorAll('td'));

            if (cells.length < 4) {
                continue;
            }

            const name = (cells[0].innerText || "").trim();
            const registrationDate = (cells[1].innerText || "").trim();
            const status = (cells[2].innerText || "").trim();
            const amount = (cells[3].innerText || "").trim();

            if (!name) {
                continue;
            }

            result.push({
                name,
                registrationDate,
                status,
                amount
            });
        }

        return JSON.stringify(result);
    }
    """);

        var entries = JsonSerializer.Deserialize<List<ThgReferralEntry>>(
            entriesJson,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? new List<ThgReferralEntry>();

        return entries;
    }

    public async Task<ThgScrapingResult> RunHealthCheckAsync()
    {
        var loginUrl = _configuration["ThgScraping:LoginUrl"];
        var username = _configuration["ThgScraping:Username"];
        var password = _configuration["ThgScraping:Password"];
        var headless = bool.Parse(_configuration["ThgScraping:Headless"] ?? "true");

        if (string.IsNullOrWhiteSpace(loginUrl))
        {
            return ThgScrapingResult.Fail("LoginUrl ist nicht konfiguriert.");
        }

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return ThgScrapingResult.Fail("Benutzername oder Passwort ist nicht konfiguriert.");
        }

        using var playwright = await Playwright.CreateAsync();

        await using var browser = await playwright.Chromium.LaunchAsync(
            new BrowserTypeLaunchOptions
            {
                Headless = headless
            });

        var page = await browser.NewPageAsync();

        await page.GotoAsync(loginUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle,
            Timeout = 60000
        });
        await AcceptCookiesIfVisible(page);

        var contentBeforeLogin = await page.ContentAsync();

        if (ContainsSecurityChallenge(contentBeforeLogin))
        {
            return ThgScrapingResult.Fail(await DescribeChallengeAsync(
                page, contentBeforeLogin, "Vor Login", captureScreenshot: true));
        }

        await page.FillAsync("[data-testid='loginEmail']", username);

        await page.FillAsync("#password", password);

        await page.ClickAsync("button[type='submit']");

        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);

        await Task.Delay(3000);

        var currentUrl = page.Url;

        var contentAfterLogin = await page.ContentAsync();

        if (ContainsSecurityChallenge(contentAfterLogin))
        {
            return ThgScrapingResult.Fail(await DescribeChallengeAsync(
                page, contentAfterLogin, "Nach Login", captureScreenshot: false));
        }

        if (currentUrl.Contains("login", StringComparison.OrdinalIgnoreCase))
        {
            return ThgScrapingResult.Fail("Login fehlgeschlagen oder weiterhin auf Login-Seite.");
        }

        var referralUrl = _configuration["ThgScraping:ReferralUrl"];

        if (string.IsNullOrWhiteSpace(referralUrl))
        {
            return ThgScrapingResult.Fail("ReferralUrl ist nicht konfiguriert.");
        }

        await page.GotoAsync(referralUrl, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle,
            Timeout = 60000
        });

        await page.WaitForTimeoutAsync(6000);

        var referralContent = await page.ContentAsync();

        if (ContainsSecurityChallenge(referralContent))
        {
            return ThgScrapingResult.Fail(await DescribeChallengeAsync(
                page, referralContent, "Referral-Seite", captureScreenshot: false));
        }

        var referralTitle = await page.TitleAsync();

        return ThgScrapingResult.Ok(
            $"Login erfolgreich und Referral-Seite erreichbar. Titel: {referralTitle}, URL: {page.Url}");

        
    }

    private static async Task AcceptCookiesIfVisible(IPage page)
    {
        var selectors = new[]
        {
        "#CybotCookiebotDialogBodyLevelButtonLevelOptinAllowAll",
        "#CybotCookiebotDialogBodyButtonAccept",
        "button:has-text('Alle akzeptieren')",
        "button:has-text('Akzeptieren')",
        "button:has-text('OK')"
    };

        foreach (var selector in selectors)
        {
            try
            {
                var button = page.Locator(selector);

                if (await button.CountAsync() > 0 && await button.First.IsVisibleAsync())
                {
                    await button.First.ClickAsync(new LocatorClickOptions
                    {
                        Timeout = 5000
                    });

                    await page.WaitForTimeoutAsync(1000);

                    return;
                }
            }
            catch
            {
            }
        }
    }

    private static readonly string[] SecurityTerms =
    [
        "captcha",
        "cloudflare",
        "sicherheitsabfrage",
        "ich bin kein roboter",
        "verify you are human"
    ];

    private static string[] FindSecurityTerms(string value) =>
        SecurityTerms.Where(term =>
            value.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();

    // Do not weaken the existing safety gate based on diagnostics alone.
    private static bool ContainsSecurityChallenge(string html) =>
        FindSecurityTerms(html).Length > 0;

    private async Task<string> DescribeChallengeAsync(
        IPage page, string html, string stage, bool captureScreenshot)
    {
        var htmlHits = string.Join(", ", FindSecurityTerms(html));
        var visibleHits = "nicht ermittelbar";
        var loginForm = "nicht ermittelbar";
        var origin = "unbekannt";
        var title = "nicht ermittelt";
        var screenshot = "nicht gespeichert";

        try
        {
            // Only known terms are reported, never the full page text.
            var visibleText = await page.Locator("body").InnerTextAsync(
                new LocatorInnerTextOptions { Timeout = 5000 });
            var matches = FindSecurityTerms(visibleText);
            visibleHits = matches.Length == 0 ? "keine" : string.Join(", ", matches);

            var emailVisible = await page.Locator("[data-testid='loginEmail']").First.IsVisibleAsync();
            var passwordVisible = await page.Locator("#password").First.IsVisibleAsync();
            loginForm = emailVisible && passwordVisible ? "sichtbar" : "nicht sichtbar";
        }
        catch (Exception ex)
        {
            _logger.LogWarning("THG Diagnose: Seitenmerkmale nicht lesbar ({ErrorType}).",
                ex.GetType().Name);
        }

        if (Uri.TryCreate(page.Url, UriKind.Absolute, out var currentUri))
        {
            // No query strings, tokens or credentials in logs.
            origin = currentUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        }

        // Only capture the fresh page before submitting credentials, and only
        // during an explicitly requested health check. Never capture referrals.
        if (captureScreenshot && stage == "Vor Login")
        {
            try
            {
                title = await page.TitleAsync();

                var directory = Path.Combine(Path.GetTempPath(), "toolbox-thg-diagnostics");
                if (OperatingSystem.IsWindows())
                    Directory.CreateDirectory(directory);
                else
                {
                    Directory.CreateDirectory(directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    File.SetUnixFileMode(directory,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }

                // Keep only the latest diagnostic image; no public web directory.
                var path = Path.Combine(directory, "login-challenge.png");
                var image = await page.ScreenshotAsync(new PageScreenshotOptions
                {
                    Timeout = 10000,
                    Mask = new[] { page.Locator("input, textarea, [contenteditable]") }
                });
                await File.WriteAllBytesAsync(path, image);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

                screenshot = path;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("THG Diagnose: Screenshot nicht gespeichert ({ErrorType}).",
                    ex.GetType().Name);
            }
        }

        _logger.LogWarning(
            "THG Scraping-Diagnose: Phase={Stage}; Origin={Origin}; Titel={Title}; HTML-Treffer={HtmlHits}; Sichtbarer Text={VisibleHits}; Login-Formular={LoginForm}; Screenshot={Screenshot}. Versand bleibt gesperrt.",
            stage, origin, title, htmlHits, visibleHits, loginForm, screenshot);

        return $"Sicherheitsabfrage oder Captcha erkannt ({stage}). " +
            $"HTML-Treffer: {htmlHits}; sichtbare Treffer: {visibleHits}; " +
            $"Login-Formular: {loginForm}. Details im Serverlog. Versand bleibt gesperrt.";
    }
}

public class ThgScrapingResult
{
    public bool Success { get; set; }

    public string Message { get; set; } = "";

    public static ThgScrapingResult Ok(string message)
    {
        return new ThgScrapingResult
        {
            Success = true,
            Message = message
        };
    }

    public static ThgScrapingResult Fail(string message)
    {
        return new ThgScrapingResult
        {
            Success = false,
            Message = message
        };
    }
}