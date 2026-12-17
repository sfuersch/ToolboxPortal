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

    public Task<List<ThgReferralEntry>> GetReferralEntriesAsync() =>
        ReadReferralEntriesAsync(captureScreenshot: false);

    public async Task<ThgScrapingResult> RunHealthCheckAsync()
    {
        try
        {
            var entries = await ReadReferralEntriesAsync(captureScreenshot: true);
            return ThgScrapingResult.Ok(
                $"Login und Referral-Abgleich erfolgreich. {entries.Count} Einträge gelesen. Keine Mails versendet.");
        }
        catch (InvalidOperationException ex)
        {
            return ThgScrapingResult.Fail(ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("THG Scraping-Test fehlgeschlagen ({ErrorType}).",
                ex.GetType().Name);
            return ThgScrapingResult.Fail(
                $"Scraping-Test fehlgeschlagen ({ex.GetType().Name}). Versand nicht freigegeben.");
        }
    }

    private async Task<List<ThgReferralEntry>> ReadReferralEntriesAsync(bool captureScreenshot)
    {
        var loginUrl = _configuration["ThgScraping:LoginUrl"];
        var referralUrl = _configuration["ThgScraping:ReferralUrl"];
        var username = _configuration["ThgScraping:Username"];
        var password = _configuration["ThgScraping:Password"];
        var headless = bool.Parse(_configuration["ThgScraping:Headless"] ?? "true");

        if (!Uri.TryCreate(loginUrl, UriKind.Absolute, out var loginUri)
            || loginUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Gültige HTTPS-LoginUrl fehlt.");

        if (!Uri.TryCreate(referralUrl, UriKind.Absolute, out var referralUri)
            || referralUri.Scheme != Uri.UriSchemeHttps
            || !SameOrigin(loginUri, referralUri))
            throw new InvalidOperationException("Gültige HTTPS-ReferralUrl derselben Website fehlt.");

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("Benutzername oder Passwort ist nicht konfiguriert.");

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(
            new BrowserTypeLaunchOptions { Headless = headless });
        var page = await browser.NewPageAsync();

        var loginResponse = await page.GotoAsync(loginUri.AbsoluteUri, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle,
            Timeout = 60000
        });

        await EnsureNoSecurityChallengeAsync(page, "Vor Login", captureScreenshot, loginResponse);
        await AcceptCookiesIfVisible(page);
        await EnsureNoSecurityChallengeAsync(page, "Vor Login", captureScreenshot, loginResponse);

        if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var actualLogin)
            || !SameOrigin(loginUri, actualLogin)
            || !await page.Locator("[data-testid='loginEmail']").First.IsVisibleAsync()
            || !await page.Locator("#password").First.IsVisibleAsync()
            || !await page.Locator("button[type='submit']").First.IsVisibleAsync())
            throw new InvalidOperationException("Erwartetes Login-Formular nicht sichtbar. Versand gesperrt.");

        await page.FillAsync("[data-testid='loginEmail']", username);
        await page.FillAsync("#password", password);
        await page.ClickAsync("button[type='submit']");
        await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await page.WaitForTimeoutAsync(6000);

        await EnsureNoSecurityChallengeAsync(page, "Nach Login", false);
        if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var afterLogin)
            || !SameOrigin(loginUri, afterLogin)
            || afterLogin.AbsolutePath.Contains("login", StringComparison.OrdinalIgnoreCase)
            || await page.Locator("#password").First.IsVisibleAsync())
            throw new InvalidOperationException("Login nicht bestätigt. Versand gesperrt.");

        var referralResponse = await page.GotoAsync(referralUri.AbsoluteUri, new PageGotoOptions
        {
            WaitUntil = WaitUntilState.NetworkIdle,
            Timeout = 60000
        });
        await page.WaitForTimeoutAsync(6000);
        await EnsureNoSecurityChallengeAsync(page, "Referral-Seite", false, referralResponse);

        if (!Uri.TryCreate(page.Url, UriKind.Absolute, out var actualReferral)
            || !SameOrigin(referralUri, actualReferral)
            || !string.Equals(referralUri.AbsolutePath.TrimEnd('/'),
                actualReferral.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            || await page.Locator("#password").First.IsVisibleAsync())
            throw new InvalidOperationException("Erwartete Referral-Seite nicht erreicht. Versand gesperrt.");

        var entriesJson = await page.EvaluateAsync<string>(
        """
        () => {
            const visible = el => el.getClientRects().length > 0
                && getComputedStyle(el).visibility !== 'hidden';
            const normalized = s => (s || '').trim().toLowerCase();
            const tables = Array.from(document.querySelectorAll('table')).filter(visible);
            const candidates = tables.filter(table => {
                const headers = Array.from(table.querySelectorAll('thead th')).map(
                    th => normalized(th.innerText));
                return headers.length >= 4
                    && /name|freund|kunde|empfehl|geworben/.test(headers[0])
                    && /datum|date|registr/.test(headers[1])
                    && /status/.test(headers[2])
                    && /betrag|prämie|bonus|amount|vergütung|gutschrift|auszahlung/.test(headers[3]);
            });
            if (candidates.length !== 1) return JSON.stringify({error:"Referral-Tabelle nicht eindeutig erkannt."});
            const table = candidates[0];
            const rows = Array.from(table.querySelectorAll('tbody tr')).filter(visible);
            if (!rows.length) return JSON.stringify({error:"Keine Referral-Datenzeilen gefunden."});
            const entries = [];
            for (const row of rows) {
                const cells = Array.from(row.querySelectorAll('td'));
                if (cells.length < 4) return JSON.stringify({error:"Unerwartete Tabellenzeile."});
                const [name, registrationDate, status, amount] =
                    cells.slice(0, 4).map(cell => (cell.innerText || "").trim());
                if (!name || !registrationDate || !status)
                    return JSON.stringify({error:"Unvollständige Referral-Datenzeile."});
                entries.push({name, registrationDate, status, amount});
            }
            return JSON.stringify({entries});
        }
        """);

        using var result = JsonDocument.Parse(entriesJson);
        if (result.RootElement.TryGetProperty("error", out var error))
            throw new InvalidOperationException($"{error.GetString()} Versand gesperrt.");

        var entries = JsonSerializer.Deserialize<List<ThgReferralEntry>>(
            result.RootElement.GetProperty("entries").GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        if (entries == null || entries.Count == 0)
            throw new InvalidOperationException("Keine plausiblen Referral-Daten. Versand gesperrt.");

        _logger.LogInformation("THG Registrierungsabgleich: {Count} Referral-Einträge gelesen.", entries.Count);
        return entries;
    }

    private static bool SameOrigin(Uri expected, Uri actual) =>
        expected.Scheme == actual.Scheme
        && string.Equals(expected.Host, actual.Host, StringComparison.OrdinalIgnoreCase)
        && expected.Port == actual.Port;

    private async Task EnsureNoSecurityChallengeAsync(
        IPage page, string stage, bool captureScreenshot, IResponse? response = null)
    {
        var html = await page.ContentAsync();
        var title = await page.TitleAsync();
        var visibleText = await page.Locator("body").InnerTextAsync(
            new LocatorInnerTextOptions { Timeout = 5000 });

        // A Cloudflare CDN reference alone is not a security challenge.
        // Keep all other previous matches and challenge-specific indicators.
        var htmlChallenge = FindSecurityTerms(html)
            .Any(term => !string.Equals(term, "cloudflare", StringComparison.OrdinalIgnoreCase))
            || html.Contains("cf-chl-", StringComparison.OrdinalIgnoreCase)
            || html.Contains("/cdn-cgi/challenge-platform/", StringComparison.OrdinalIgnoreCase)
            || html.Contains("challenges.cloudflare.com", StringComparison.OrdinalIgnoreCase)
            || html.Contains("turnstile", StringComparison.OrdinalIgnoreCase);

        var visibleChallenge = FindSecurityTerms(visibleText).Length > 0
            || FindSecurityTerms(title).Length > 0
            || title.Contains("Just a moment", StringComparison.OrdinalIgnoreCase)
            || visibleText.Contains("checking your browser", StringComparison.OrdinalIgnoreCase)
            || visibleText.Contains("verify that you are human", StringComparison.OrdinalIgnoreCase)
            || visibleText.Contains("bestätigen Sie, dass Sie ein Mensch sind", StringComparison.OrdinalIgnoreCase);

        if (htmlChallenge || visibleChallenge || (response != null && !response.Ok))
        {
            var markers = new[] { "cf-chl-", "/cdn-cgi/challenge-platform/",
                "challenges.cloudflare.com", "turnstile" }
                .Where(marker => html.Contains(marker, StringComparison.OrdinalIgnoreCase));
            var httpStatus = response?.Status.ToString() ?? "nicht verfügbar";
            _logger.LogWarning(
                "THG Scraping-Diagnose: Phase={Stage}; HTTP={HttpStatus}; HTML-Challenge={HtmlChallenge}; sichtbare Challenge={VisibleChallenge}; spezifische HTML-Indikatoren={Markers}; Titel-Treffer={TitleHits}.",
                stage, httpStatus, htmlChallenge, visibleChallenge,
                string.Join(", ", markers), string.Join(", ", FindSecurityTerms(title)));

            throw new InvalidOperationException(await DescribeChallengeAsync(
                page, html, stage, captureScreenshot));
        }

        if (html.Contains("cloudflare", StringComparison.OrdinalIgnoreCase))
            _logger.LogInformation(
                "THG Scraping-Diagnose: Phase={Stage}; nur allgemeiner Cloudflare-HTML-Treffer, keine Challenge-Indikatoren.",
                stage);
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