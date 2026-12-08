using Microsoft.Playwright;

namespace Capataz.Tests;

/// <summary>
/// Not a real test: takes the screenshots of the Web UI that go into docs/ui, using the Edge that comes with the
/// system (no "playwright install"). It only runs when CAPATAZ_UI_CAPTURE (the server URL, e.g. http://127.0.0.1:5317)
/// and CAPATAZ_UI_SEED (the server's data directory, where <see cref="UiDemoSeeder"/> wrote seeded.txt) are set;
/// otherwise it returns at once and passes. The output goes to CAPATAZ_UI_OUT, or to docs/ui of the repository.
/// </summary>
public class UiCapture
{
    private const int Width = 1360;
    private const int Height = 900;

    [Fact]
    public async Task CaptureScreens()
    {
        var url = Environment.GetEnvironmentVariable("CAPATAZ_UI_CAPTURE");
        var seedDir = Environment.GetEnvironmentVariable("CAPATAZ_UI_SEED");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(seedDir))
            return;

        var ids = ReadSeeded(Path.Combine(seedDir, "seeded.txt"));
        var outDir = Environment.GetEnvironmentVariable("CAPATAZ_UI_OUT") is { Length: > 0 } custom
            ? custom
            : Path.Combine(FindRepoRoot(), "docs", "ui");
        Directory.CreateDirectory(outDir);
        var baseUrl = url.TrimEnd('/');

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Channel = "msedge", Headless = true });
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = Width, Height = Height },
            Locale = "pt-BR",
        });

        // Approved job with a plan: the whole thread (plan, subtasks, integration, tests, delivery).
        var page = await OpenJobAsync(context, baseUrl, ids["approved"], "Entregue");
        await Shot(page, outDir, "detalhe-pedido.png");

        // Finished without a test command.
        page = await OpenJobAsync(context, baseUrl, ids["unverified"], "Concluído sem verificação");
        await Shot(page, outDir, "sem-verificacao.png");

        // No-plan job that failed and was replanned as a second job.
        page = await OpenJobAsync(context, baseUrl, ids["escalated"], "Replanejado");
        await page.GetByText("Entregue", new PageGetByTextOptions { Exact = true }).First
            .WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await Shot(page, outDir, "pedido-escalado.png");

        // The commands editor (the gear next to the project in the sidebar).
        await page.Locator("button[aria-label^='Comandos de']").First.ClickAsync();
        await page.Locator(".cmd-editor").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await Shot(page, outDir, "edicao-comandos.png");
    }

    private static async Task<IPage> OpenJobAsync(IBrowserContext context, string baseUrl, string jobId, string waitForText)
    {
        var page = await context.NewPageAsync();
        await page.GotoAsync($"{baseUrl}/#/job/{jobId}");
        await page.GetByText(waitForText).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 30_000 });
        return page;
    }

    private static async Task Shot(IPage page, string outDir, string name)
    {
        // Let the transitions and the fonts settle before the picture.
        await page.WaitForTimeoutAsync(600);
        await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(outDir, name) });
    }

    private static Dictionary<string, string> ReadSeeded(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Run UiDemoSeeder first (CAPATAZ_UI_SEED, CAPATAZ_UI_REPO): {path} does not exist.");
        return File.ReadAllLines(path)
            .Select(line => line.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim());
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Capataz.sln")))
                return dir.FullName;
        throw new InvalidOperationException("Capataz.sln was not found above the test output directory.");
    }
}
