using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Fleet;
using Capataz.Core.Git;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Usage data of several installations in one: what leaves, how it arrives and who may send it.</summary>
public class FleetTests
{
    private static readonly DateTimeOffset From = UsageEnv.Utc(2026, 3, 1, 0), To = UsageEnv.Utc(2026, 4, 1, 0);

    // ---- what leaves an installation ----

    private static readonly Dictionary<string, Type> Payloads = new()
    {
        [JobEventTypes.PlanAmended] = typeof(PlanAmendment),
        [JobEventTypes.TextFinished] = typeof(TextFinished),
    };

    /// <summary>The payload type of an event, with every text in it set to <paramref name="text"/>.</summary>
    private static TaskEvent Filled(string type, string text)
    {
        var payload = Payloads.GetValueOrDefault(type)
            ?? typeof(JobCreated).Assembly.GetType("Capataz.Core.Events."
                + string.Concat(type.Split('.', '_').Select(p => char.ToUpperInvariant(p[0]) + p[1..])), throwOnError: true)!;
        var value = JsonSerializer.SerializeToElement(Fill(payload, text, 0), payload, CapatazJson.Options);
        return new TaskEvent(1, "t", 1, type, UsageEnv.Utc(2026, 3, 9), value, "j", text);
    }

    private static object? Fill(Type type, string text, int depth)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return text;
        if (type.IsValueType) return Activator.CreateInstance(type);
        if (depth > 6) return null;
        if (type.IsGenericType && type.GetGenericArguments() is var args)
        {
            if (args.Length == 2)
            {
                var map = (System.Collections.IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(args))!;
                map[Fill(args[0], text, depth + 1)!] = Fill(args[1], text, depth + 1);
                return map;
            }
            var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(args))!;
            list.Add(Fill(args[0], text, depth + 1));
            return list;
        }
        var constructor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        return constructor?.Invoke([.. constructor.GetParameters().Select(p => Fill(p.ParameterType, text, depth + 1))]);
    }

    private static IEnumerable<string> PathsWith(JsonElement e, string text, string path = "") => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().SelectMany(p =>
            (p.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ? ["a key of " + path] : Array.Empty<string>())
            .Concat(PathsWith(p.Value, text, path.Length == 0 ? p.Name : $"{path}.{p.Name}"))),
        JsonValueKind.Array => e.EnumerateArray().SelectMany(i => PathsWith(i, text, path)),
        JsonValueKind.String when e.GetString()!.Contains(text, StringComparison.OrdinalIgnoreCase) => [path],
        _ => [],
    };

    /// <summary>The last name of a path; in "workers" what follows is the hash of a subtask.</summary>
    private static string Field(string path) => path.StartsWith("workers.", StringComparison.Ordinal) ? "workers" : path.Split('.')[^1];

    [Fact]
    public void No_text_someone_wrote_leaves_the_installation()
    {
        var reducer = new FleetReducer(_ => "repo-key");

        // A sentence or a path goes nowhere, whatever field it is in.
        foreach (var type in FleetReducer.Types)
            foreach (var text in new[] { "Corrija o login, por favor!", @"C:\clientes\acme\Login.cs" })
            {
                var sent = reducer.Reduce(Filled(type, text))!;
                Assert.Empty(PathsWith(sent.Payload, text));
                Assert.DoesNotContain(text, sent.SubtaskId);
            }

        // A single word only goes in the fields with a vocabulary: workers, models and codes of Capataz.
        var words = FleetReducer.Types
            .SelectMany(type => PathsWith(reducer.Reduce(Filled(type, "acme"))!.Payload, "acme").Select(Field))
            .Distinct().Order(StringComparer.Ordinal);
        Assert.Equal(
            ["effort", "exit", "failureKind", "kind", "lead", "model", "plannedEffort", "plannedModel", "plannedWorker", "provider",
                "reason", "role", "source", "target", "trigger", "verdict", "worker", "workers"],
            words);
        // "reason" is a code in a route and in a refusal; the reason of a failure is text.
        Assert.Equal([JobEventTypes.PlanRequested, JobEventTypes.SubtaskBlocked, JobEventTypes.SubtaskScheduled, JobEventTypes.RepairStarted],
            FleetReducer.Types.Where(type => PathsWith(reducer.Reduce(Filled(type, "acme"))!.Payload, "acme").Any(p => Field(p) == "reason")));
    }

    [Theory]
    [InlineData("git@github.com:Owner/Repo.git")]
    [InlineData("https://user:key@github.com/owner/repo")]
    [InlineData("ssh://git@github.com/owner/repo.git/\n")]
    public void The_same_origin_has_one_key_however_it_was_cloned(string url) =>
        Assert.Equal("github.com/owner/repo", RepoFingerprint.Normalize(url));

    // ---- how it arrives ----

    private const string RemoteIpHeader = "X-Test-Remote-Ip";

    private sealed class RemoteIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nxt) =>
            {
                if (context.Request.Headers.TryGetValue(RemoteIpHeader, out var ip))
                    context.Connection.RemoteIpAddress = IPAddress.Parse(ip.ToString());
                await nxt();
            });
            next(app);
        };
    }

    /// <summary>A central installation reached from another machine.</summary>
    private sealed class Hub : IDisposable
    {
        private readonly CapatazFactory _root = new();
        private readonly WebApplicationFactory<Program> _factory;

        public Hub(bool receive = true)
        {
            _root.Settings["Capataz:Remote:Listen"] = "0.0.0.0:5317";
            _root.Settings["Capataz:Fleet:Receive"] = receive ? "true" : "false";
            _factory = _root.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, RemoteIpStartupFilter>()));
            Local = _factory.CreateClient();
            Remote = _factory.CreateClient();
            Remote.DefaultRequestHeaders.Add(RemoteIpHeader, "10.147.17.8");
        }

        public HttpClient Local { get; }
        public HttpClient Remote { get; }
        public T Get<T>() where T : notnull => _factory.Services.GetRequiredService<T>();

        public void Dispose()
        {
            Local.Dispose();
            Remote.Dispose();
            _factory.Dispose();
            _root.Dispose();
        }
    }

    private static FleetOutbox Outbox(UsageEnv env) => new(new PooledDbContextFactory<CapatazDbContext>(
        new DbContextOptionsBuilder<CapatazDbContext>().UseSqlite($"Data Source={env.Paths.DatabasePath};Pooling=False").Options),
        new RepoFingerprint(new GitClient()));

    private static async Task SplitJobAsync(UsageEnv env)
    {
        var at = UsageEnv.Utc(2026, 3, 9);
        var plan = new Plan([
            new Subtask("login-form", "Login", "Fix the login", ["src/a.cs"], [], "done", "dsh"),
            new Subtask("login-tests", "Tests", "Test the login", ["src/b.cs"], ["login-form"], "done", "dsh")]);
        await env.JobCreatedAsync("job1", at, UsageEnv.Lead(100, 10, 0.5m, 1000));
        await env.Store.AppendAsync("job1", JobEventTypes.PlanCreated,
            new PlanCreated(1, plan, [], [UsageEnv.Lead(1000, 100, 0.2m, 3000)]), new EventScope("job1", null));
        foreach (var id in new[] { "login-form", "login-tests" })
        {
            var scope = new EventScope("job1", id);
            await env.Store.AppendAsync("job1", JobEventTypes.SubtaskScheduled, new SubtaskScheduled(id, "t-" + id, "dsh", "b", []), new EventScope("job1", null));
            await env.Store.AppendAsync("t-" + id, EventTypes.WorkerStarted, new WorkerStarted("dsh"), scope);
            env.Time.Now += TimeSpan.FromSeconds(10);
            await env.Store.AppendAsync("t-" + id, EventTypes.WorkerFinished,
                new WorkerFinished(0, new TokenUsage(50, 5, 1, 7, 0), 10_000, false, false, "I fixed the login", 0.1m), scope);
            await env.Store.AppendAsync("t-" + id, EventTypes.TaskCompleted, new TaskCompleted(true), scope);
        }
        await env.RepairFinishedAsync("job1", 2, "claude", 30, 3, 0.4m, 500, env.Time.Now);
        await env.JobCompletedAsync("job1", false, env.Time.Now);
        await env.Store.AppendAsync("job1", JobEventTypes.JobMerged, new JobMerged("abc", "ui"), new EventScope("job1", null));
    }

    [Fact]
    public async Task The_central_installation_shows_the_statistics_the_other_one_has()
    {
        using var env = await UsageEnv.CreateAsync(UsageEnv.Utc(2026, 3, 9));
        await SplitJobAsync(env);
        var local = await new StatsService(env.Store, Options.Create(new CapatazOptions())).GetAsync(From, To, default);
        Assert.NotNull(local.Swarm);

        using var hub = new Hub();
        var notebook = InstallationIdentity.Load(env.Paths.Root, "notebook");
        Assert.Equal(notebook.Id, InstallationIdentity.Load(env.Paths.Root, "renamed").Id);
        FleetSender Sender() => new(Outbox(env), hub.Remote, notebook, FleetSender.ParseHub("localhost")!, hub.Get<FleetToken>().GetOrCreate());
        var sender = Sender();
        var sent = await sender.SendPendingAsync(default);
        Assert.True(sent > 0);

        // Only what is new goes, also after a restart of the sender.
        await env.WorkerAsync("job2", "t2", "dsh", 5, 5, 0.3m, 10, UsageEnv.Utc(2026, 3, 10));
        Assert.Equal(2, await sender.SendPendingAsync(default));
        Assert.Equal(0, await Sender().SendPendingAsync(default));

        // A cursor of a log that was replaced sends everything again, and nothing counts twice.
        await hub.Get<FleetStore>().AppendAsync(new FleetBatch(notebook, new FleetCursor(3, "another#9"), []), default);
        Assert.Equal(sent + 2, await Sender().SendPendingAsync(default));

        local = await new StatsService(env.Store, Options.Create(new CapatazOptions())).GetAsync(From, To, default);
        foreach (var which in new[] { "notebook", FleetService.All })
        {
            var json = await hub.Local.GetStringAsync(
                $"/stats?installation={which}&from={Uri.EscapeDataString(From.ToString("O"))}&to={Uri.EscapeDataString(To.ToString("O"))}");
            // All but this one, which reads events that stay at home.
            Assert.NotNull(local.Delivery);
            Assert.Equal(JsonSerializer.Serialize(local with { Delivery = null }, CapatazJson.Options), json);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await hub.Local.GetAsync("/stats?installation=other")).StatusCode);

        var fleet = JsonSerializer.Deserialize<FleetStatus>(await hub.Local.GetStringAsync("/fleet"), CapatazJson.Options)!;
        Assert.Equal((notebook.Id, "notebook", sent + 2L), (fleet.Installations.Single().Id, fleet.Installations[0].Name, fleet.Installations[0].Events));
        // Not in the log of the server: it would resume the jobs of another machine.
        Assert.Empty(await hub.Get<IEventStore>().ListJobIdsAsync());
    }

    [Fact]
    public async Task The_fleet_token_only_opens_the_sending_of_data()
    {
        static HttpRequestMessage Request(HttpMethod method, string path, string? token)
        {
            var request = new HttpRequestMessage(method, path);
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (method == HttpMethod.Post)
                request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            return request;
        }

        using var hub = new Hub();
        var fleet = hub.Get<FleetToken>().GetOrCreate();
        var remote = hub.Get<RemoteToken>().GetOrCreate();
        async Task<HttpStatusCode> Status(HttpClient client, HttpMethod method, string path, string? token) =>
            (await client.SendAsync(Request(method, path, token))).StatusCode;

        Assert.NotEqual(fleet, remote);
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(hub.Remote, HttpMethod.Post, "/fleet/events", null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(hub.Remote, HttpMethod.Post, "/fleet/events", remote));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(hub.Local, HttpMethod.Post, "/fleet/events", null));
        // Accepted, and then the empty batch is refused.
        Assert.Equal(HttpStatusCode.BadRequest, await Status(hub.Remote, HttpMethod.Post, "/fleet/events", fleet));
        foreach (var path in new[] { "/health", "/fleet", "/stats" })
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(hub.Remote, HttpMethod.Get, path, fleet));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(hub.Remote, HttpMethod.Post, "/jobs", fleet));

        using var closed = new Hub(receive: false);
        Assert.Equal(HttpStatusCode.Unauthorized,
            await Status(closed.Remote, HttpMethod.Post, "/fleet/events", closed.Get<FleetToken>().GetOrCreate()));
    }
}
