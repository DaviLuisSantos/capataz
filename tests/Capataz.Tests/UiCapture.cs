using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Capataz.Tests;

/// <summary>
/// Not a real test: takes the screenshots of the Web UI that go into docs/ui, using the Edge that comes with the
/// system (no "playwright install"). It only runs when CAPATAZ_UI_CAPTURE (the server URL, e.g. http://127.0.0.1:5317)
/// and CAPATAZ_UI_SEED (the server's data directory, where <see cref="UiDemoSeeder"/> wrote seeded.txt) are set;
/// otherwise it returns at once and passes. The output goes to CAPATAZ_UI_OUT, or to docs/ui of the repository.
/// With CAPATAZ_UI_CAPTURE=self the other captures run instead: each starts a server of its own, on a free port and with
/// temporary data, in the light and in the dark theme. They need ffmpeg on the PATH, and a current wwwroot (npm run build).
/// Their pictures show local paths, so without CAPATAZ_UI_OUT they go to "capataz-ui" in the temporary folder, not to docs/ui.
/// </summary>
public class UiCapture
{
    private const int Width = 1360;
    private const int Height = 900;
    private const string Self = "self";
    private const string UseAnyway = "Usar esta pasta mesmo assim";

    /// <summary>The suffix of the pictures and the theme of the interface.</summary>
    private static readonly (string Name, string Theme)[] Themes = [("claro", "cal"), ("escuro", "prumo")];

    [Fact]
    public async Task CaptureScreens()
    {
        var url = Environment.GetEnvironmentVariable("CAPATAZ_UI_CAPTURE");
        var seedDir = Environment.GetEnvironmentVariable("CAPATAZ_UI_SEED");
        if (string.IsNullOrWhiteSpace(url) || url == Self || string.IsNullOrWhiteSpace(seedDir))
            return;

        var ids = ReadSeeded(Path.Combine(seedDir, "seeded.txt"));
        var outDir = OutDir();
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

        // The commands editor (the gear next to the project in the sidebar, in the view by project, shown on hover).
        await page.GetByText("Por projeto", new PageGetByTextOptions { Exact = true }).ClickAsync();
        await page.Locator(".ptree-main").First.HoverAsync();
        await page.Locator("button[aria-label^='Comandos de']").First.ClickAsync();
        await page.Locator(".cmd-editor").WaitForAsync(new LocatorWaitForOptions { Timeout = 15_000 });
        await Shot(page, outDir, "edicao-comandos.png");

        // The activity timeline of the five seeded cases. Best effort: a case whose timeline does not show up (the UI changed)
        // is skipped, so the pictures above are never lost to it.
        foreach (var key in new[] { "activity-running", "activity-done", "activity-failed", "activity-old", "activity-big" })
        {
            if (!ids.TryGetValue(key, out var jobId))
                continue;
            var timeline = await context.NewPageAsync();
            await timeline.GotoAsync($"{baseUrl}/#/job/{jobId}");
            try
            {
                var more = timeline.GetByText("Ver atividade").First;
                await timeline.Locator(".tl-wrap").Or(more).First.WaitForAsync(new LocatorWaitForOptions { Timeout = 20_000 });
                if (await more.CountAsync() > 0)
                    await more.ClickAsync(new LocatorClickOptions { Timeout = 5_000 });
                await timeline.Locator(".tl-wrap").First.WaitForAsync(new LocatorWaitForOptions { Timeout = 20_000 });
                // The box is there before the events are.
                await Assertions.Expect(timeline.GetByText("Carregando a atividade")).ToHaveCountAsync(0, new() { Timeout = 20_000 });
                await Shot(timeline, outDir, $"{key}.png");
            }
            catch (Exception e) when (e is TimeoutException or PlaywrightException)
            {
                // The timeline did not render for this case.
            }
        }
    }

    /// <summary>The attachments of a project (one with a thumbnail) and the Preview tab with a file of each kind.</summary>
    [Fact, Trait("Category", "Slow")]
    public async Task CaptureAttachmentsAndPreview()
    {
        if (Environment.GetEnvironmentVariable("CAPATAZ_UI_CAPTURE") != Self)
            return;

        var outDir = OutDir();
        using var files = new TempDir("capataz-files");
        using var repo = await TempGitRepo.CreateAsync();
        using var server = StartServer(out var baseUrl);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Channel = "msedge", Headless = true });
        var samples = await WriteSamplesAsync(browser, files.Path);

        using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
        using var created = await client.PostAsJsonAsync("/workspaces", new { name = "Relatório trimestral" });
        created.EnsureSuccessStatusCode();
        var workspaceId = (await created.Content.ReadFromJsonAsync<WorkspaceDetail>(CapatazJson.Options))!.Workspace.Id;
        var jobId = await SeedDeliveryAsync(server.Services, repo, workspaceId, samples);

        foreach (var (suffix, theme) in Themes)
        {
            await using var context = await NewContextAsync(browser, theme, Width, Height);
            var page = await OpenJobAsync(context, baseUrl, jobId, "Relatório do trimestre");

            await page.Locator(".pane-head").GetByRole(AriaRole.Button, new() { Name = "Contexto" }).ClickAsync();
            if (suffix == Themes[0].Name)
                await page.Locator(".ctx-drawer input[type=file]").SetInputFilesAsync([samples["capa.png"], samples["relatorio.pdf"], samples["resumo.md"]]);
            await Assertions.Expect(page.Locator(".ctx-item")).ToHaveCountAsync(3);
            await page.Locator(".ctx-thumb").ScrollIntoViewIfNeededAsync();
            await page.WaitForFunctionAsync("() => { const i = document.querySelector('.ctx-thumb'); return i.complete && i.naturalWidth > 0; }");
            // The notice of the upload goes away on its own.
            await Assertions.Expect(page.Locator(".ctx-notice")).ToHaveCountAsync(0);
            await Shot(page, outDir, $"anexos-{suffix}.png");

            await page.RunAndWaitForResponseAsync(
                () => page.Locator(".side-panel-tab", new() { HasText = "Prévia" }).ClickAsync(),
                r => r.Headers.TryGetValue("content-type", out var type) && type == "application/pdf");
            // The frame at one second, sought and painted: having the data is not enough.
            var video = page.Locator(".preview-tab video");
            await video.EvaluateAsync("""
                v => Promise.all([
                  new Promise(done => v.addEventListener('seeked', done, { once: true })),
                  new Promise(done => v.requestVideoFrameCallback(done)),
                  Promise.resolve(v.currentTime = 1),
                ]).then(() => {})
                """).WaitAsync(TimeSpan.FromSeconds(30));
            await StillAsync(video);
            foreach (var (name, picture, ready) in new[]
            {
                ("abertura.mp4", "video", "video"),
                // Only proves that the frame is there: that the document opened is seen in the picture. The page is cut there
                // because the emulated viewport gives the PDF reader the width of the window; a real window fits it.
                ("relatorio.pdf", "pdf", "iframe"),
                ("resumo.md", "markdown", ".file-text h1"), ("vendas.csv", "csv", ".file-text table"),
            })
            {
                var item = page.Locator(".preview-tab .frame-item", new() { Has = page.Locator($"figcaption [title='{name}']") });
                // With more than one file, the content of a text one shows on a click.
                if (ready.StartsWith(".file-text"))
                    await item.Locator("summary").ClickAsync();
                await item.Locator(ready).First.WaitForAsync();
                await item.EvaluateAsync("e => e.scrollIntoView({ block: 'start' })");
                await Shot(page, outDir, $"previa-{picture}-{suffix}.png");
            }
        }
    }

    /// <summary>A folder without git: browsed in the picker, its row reached with the keyboard, accepted, and after a reload.</summary>
    [Fact, Trait("Category", "Slow")]
    public async Task CapturePlainFolderAdoption()
    {
        if (Environment.GetEnvironmentVariable("CAPATAZ_UI_CAPTURE") != Self)
            return;

        var outDir = OutDir();
        using var root = new TempDir("capataz-plain");
        var folder = Path.Combine(root.Path, "clientes");
        foreach (var name in new[] { "Contratos 2026", "Fotos", "Notas fiscais" })
            Directory.CreateDirectory(Path.Combine(folder, name));
        await File.WriteAllTextAsync(Path.Combine(folder, "lista.txt"), "Ana\nBruno\n");
        using var server = StartServer(out var baseUrl);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Channel = "msedge", Headless = true });

        foreach (var (suffix, theme, width, height) in Themes.SelectMany(t => new[]
        {
            ($"{t.Name}", t.Theme, Width, Height), ($"estreito-{t.Name}", t.Theme, 390, 800),
        }))
        {
            // A context has its own localStorage: nothing is accepted at the start of each round.
            await using var context = await NewContextAsync(browser, theme, width, height);
            var page = await context.NewPageAsync();
            await page.GotoAsync(baseUrl);
            await page.Locator(".empty").GetByRole(AriaRole.Button, new() { NameRegex = new("Escolher pasta|Trocar") }).First.ClickAsync();
            var field = page.Locator(".picker input");
            await field.FillAsync(folder + Path.DirectorySeparatorChar);

            var adopt = page.Locator(".picker-item", new() { HasText = UseAnyway });
            await adopt.WaitForAsync();
            await Assertions.Expect(adopt).ToHaveAttributeAsync("aria-selected", "false");
            await Shot(page, outDir, $"pasta-sem-git-{suffix}.png");

            // The action is the last row, and the list wraps around.
            await field.PressAsync("ArrowUp");
            await Assertions.Expect(adopt).ToHaveAttributeAsync("aria-selected", "true");
            await Shot(page, outDir, $"pasta-sem-git-teclado-{suffix}.png");

            await field.PressAsync("Enter");
            await Assertions.Expect(page.Locator(".picker")).ToHaveCountAsync(0);
            // The warning depends on what the server says about the folder: its absence proves nothing until the page has used
            // that answer. The Contexto tab shows it: "Configurar" goes away once the folder is known not to be a repository.
            var answer = await page.RunAndWaitForResponseAsync(() => page.ReloadAsync(), r => r.Url.Contains("/ui/project?"));
            await answer.FinishedAsync();
            await Assertions.Expect(page.Locator(".pane-folder")).ToContainTextAsync("clientes");
            await page.Locator(".empty h1").WaitForAsync();
            await page.Locator(".pane-head").GetByRole(AriaRole.Button, new() { Name = "Contexto" }).ClickAsync();
            var panel = page.Locator(".side-panel");
            await panel.GetByText("Comandos").First.WaitForAsync();
            await Assertions.Expect(panel.GetByRole(AriaRole.Button, new() { Name = "Configurar" })).ToHaveCountAsync(0);
            await panel.Locator(".side-panel-head > .icon-btn").ClickAsync();
            await Assertions.Expect(panel).ToHaveCountAsync(0);
            await Assertions.Expect(page.GetByText(UseAnyway)).ToHaveCountAsync(0);
            await Shot(page, outDir, $"pasta-sem-git-recarregada-{suffix}.png");

            // It is the saved choice that hides the warning.
            await page.EvaluateAsync("localStorage.removeItem('capataz.acceptedFolders')");
            await page.ReloadAsync();
            await page.GetByText(UseAnyway).First.WaitForAsync();
        }
    }

    /// <summary>A real server on a free port, with temporary data and no real worker.</summary>
    private static CapatazFactory StartServer(out string baseUrl)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        var server = new CapatazFactory();
        server.Settings["Capataz:Port"] = port.ToString();
        server.Settings["Capataz:PlainFolders:Enabled"] = "true";
        server.UseKestrel();
        server.StartServer();
        baseUrl = $"http://127.0.0.1:{port}";
        return server;
    }

    private static async Task<IBrowserContext> NewContextAsync(IBrowser browser, string theme, int width, int height)
    {
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = height },
            Locale = "pt-BR",
        });
        await context.AddInitScriptAsync($$"""localStorage.setItem('capataz.appearance', '{"theme":"{{theme}}"}')""");
        return context;
    }

    /// <summary>One small file of each kind. The picture and the PDF are printed by the browser itself.</summary>
    private static async Task<Dictionary<string, string>> WriteSamplesAsync(IBrowser browser, string dir)
    {
        var names = new[] { "abertura.mp4", "relatorio.pdf", "resumo.md", "vendas.csv", "capa.png" };
        var samples = names.ToDictionary(n => n, n => Path.Combine(dir, n));

        await File.WriteAllTextAsync(samples["resumo.md"],
            "# Resumo do trimestre\n\nAs vendas subiram **12%** sobre o trimestre anterior.\n\n## Destaques\n\n- Três contratos novos\n- Prazo médio de `9 dias`\n\n| Mês | Vendas |\n| --- | ---: |\n| Janeiro | 120 |\n| Fevereiro | 134 |\n");
        await File.WriteAllTextAsync(samples["vendas.csv"],
            "mês,região,vendedor,vendas,observação\njaneiro,Sul,Ana,120,primeiro contrato do ano\nfevereiro,Norte,Bruno,134,\nmarço,Sul,Ana,151,\"entrega, com atraso\"\n");

        var page = await browser.NewPageAsync(new BrowserNewPageOptions { ViewportSize = new ViewportSize { Width = 640, Height = 360 } });
        await page.SetContentAsync("<body style='margin:0;font:48px sans-serif;background:linear-gradient(135deg,#1a5fbe,#f5b83d);color:#fff'><h1 style='margin:0;padding:90px 40px'>Trimestre</h1></body>");
        await page.ScreenshotAsync(new PageScreenshotOptions { Path = samples["capa.png"] });
        await page.SetContentAsync("<h1>Relatório do trimestre</h1><p>As vendas subiram 12% sobre o trimestre anterior.</p>");
        await page.PdfAsync(new PagePdfOptions { Path = samples["relatorio.pdf"], Format = "A4" });
        await page.CloseAsync();

        var start = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24:duration=2", "-pix_fmt", "yuv420p", "-movflags", "+faststart", samples["abertura.mp4"] })
            start.ArgumentList.Add(arg);
        using var ffmpeg = Process.Start(start)!;
        var error = await ffmpeg.StandardError.ReadToEndAsync();
        await ffmpeg.WaitForExitAsync();
        Assert.True(ffmpeg.ExitCode == 0, error);
        return samples;
    }

    /// <summary>A finished "general" request of the project that delivered every sample but the cover.</summary>
    private static async Task<string> SeedDeliveryAsync(IServiceProvider services, TempGitRepo repo, string workspaceId, Dictionary<string, string> samples)
    {
        var store = services.GetRequiredService<IEventStore>();
        var artifacts = services.GetRequiredService<ArtifactStore>();
        var jobId = Guid.CreateVersion7().ToString("N");
        const string prompt = "Relatório do trimestre com vídeo de abertura";
        Task Add<T>(string type, T payload) => store.AppendAsync(jobId, type, payload, new EventScope(jobId, null), CancellationToken.None);

        await Add(JobEventTypes.JobCreated, new JobCreated(repo.Path, prompt, null, null, ["fake"], "HEAD", repo.InitialCommit, false,
            SkipPlan: true, WorkspaceId: workspaceId, Kind: JobKinds.General));
        await Add(JobEventTypes.PlanCreated, new PlanCreated(1, new Plan([new Subtask("main", prompt, prompt, [], [], "Entregue.", "fake")]), [], []));
        var taskId = Guid.CreateVersion7().ToString("N");
        var branch = JobScheduler.BranchName(jobId, "main");
        await Add(JobEventTypes.SubtaskScheduled, new SubtaskScheduled("main", taskId, "fake", branch, []));
        await store.AppendAsync(taskId, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, prompt, "fake", null, 600, "HEAD", repo.InitialCommit, [], branch), new EventScope(jobId, "main"), CancellationToken.None);
        await store.AppendAsync(taskId, EventTypes.TaskCompleted, new TaskCompleted(true), CancellationToken.None);
        foreach (var name in new[] { "abertura.mp4", "relatorio.pdf", "resumo.md", "vendas.csv" })
            Assert.NotNull(await artifacts.StoreAsync(jobId, samples[name], name, ArtifactRoles.Final, null, null, null, CancellationToken.None));
        await Add(JobEventTypes.JobCompleted, new JobCompleted(false, ["main"], []));
        return jobId;
    }

    /// <summary>
    /// Waits until two pictures in a row are the same. The loading ring of the browser's player is in a closed shadow root,
    /// out of reach of a selector, and it stays for a while after the frame is there.
    /// </summary>
    private static async Task StillAsync(ILocator element)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        var last = await element.ScreenshotAsync();
        while (true)
        {
            var next = await element.ScreenshotAsync();
            if (next.AsSpan().SequenceEqual(last))
                return;
            Assert.True(DateTime.UtcNow < deadline, "The element never stopped changing.");
            last = next;
        }
    }

    private static string OutDir()
    {
        var outDir = Environment.GetEnvironmentVariable("CAPATAZ_UI_OUT") is { Length: > 0 } custom ? custom
            : Environment.GetEnvironmentVariable("CAPATAZ_UI_CAPTURE") == Self ? Path.Combine(Path.GetTempPath(), "capataz-ui")
            : Path.Combine(FindRepoRoot(), "docs", "ui");
        Directory.CreateDirectory(outDir);
        return outDir;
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
        await page.WaitForFunctionAsync("""
            () => document.fonts.status === 'loaded'
              && document.getAnimations().every(a => a.playState !== 'running' || a.effect?.getComputedTiming().endTime === Infinity)
            """);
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
