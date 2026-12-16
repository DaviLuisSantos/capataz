using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Budget;

/// <summary>
/// User-defined usage meters, read from an HTTP endpoint or from a command. Every error message is built here:
/// none carries the API key, the URL, the response body or the command's stderr.
/// </summary>
public sealed class UsageMeters(
    UsageOptions options, string workingDirectory, TimeProvider time,
    HttpMessageHandler? handler = null, Func<string, string?>? environment = null)
{
    private const int MaxLength = 1024 * 1024;
    private const int MinRefreshSeconds = 60;
    private const string DefaultColor = "#8a8f98";
    private const string NothingFound = "Nenhum dos campos configurados foi encontrado na resposta.";

    // Timeouts are per meter, so the client itself has none.
    private readonly HttpClient _http = new(
        handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) },
        disposeHandler: handler is null)
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
    };

    private readonly Func<string, string?> _environment = environment ?? Environment.GetEnvironmentVariable;
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Slot(UsageMeterOptions Meter, LazyReading<UsageEntry> Reading);

    /// <summary>The last reading of each enabled meter, at once; expired ones are refreshed in the background.</summary>
    public IReadOnlyList<UsageEntry> Peek()
    {
        var entries = new List<UsageEntry>();
        foreach (var (name, meter) in options.Meters)
        {
            if (meter is not { Enabled: true })
                continue;

            var slot = _slots.GetOrAdd(name, key => NewSlot(key, meter));
            // Reloaded configuration comes as a new options object: the old readings no longer apply.
            if (!ReferenceEquals(slot.Meter, meter))
                _slots[name] = slot = NewSlot(name, meter);

            entries.Add(slot.Reading.Peek() ?? Entry(name, meter) with { Checking = true });
        }

        return entries;
    }

    private Slot NewSlot(string name, UsageMeterOptions meter)
    {
        // Only touched by the read, and LazyReading runs one read at a time.
        UsageEntry? last = null;
        var cacheFor = TimeSpan.FromSeconds(Math.Max(MinRefreshSeconds, meter.RefreshSeconds));
        return new Slot(meter, new LazyReading<UsageEntry>(time, cacheFor, async ct =>
        {
            var fresh = await ReadAsync(name, meter, ct).ConfigureAwait(false);
            if (fresh.Error is not null && !HasData(fresh) && last is not null)
                fresh = last with { Error = fresh.Error };
            return last = fresh;
        }));
    }

    /// <summary>Reads the meter now, without cache. A failed reading comes back in <see cref="UsageEntry.Error"/>.</summary>
    public async Task<UsageEntry> ReadAsync(string name, UsageMeterOptions meter, CancellationToken ct)
    {
        var (windows, balance, error) = (meter.Source ?? "").Trim().ToLowerInvariant() switch
        {
            "http" => await ReadHttpAsync(meter, ct).ConfigureAwait(false),
            "command" => await ReadCommandAsync(meter, ct).ConfigureAwait(false),
            _ => Failure("Fonte desconhecida: use http ou command."),
        };

        var entry = Entry(name, meter) with { Windows = windows, Balance = balance, Error = error };
        return error is null || HasData(entry) ? entry with { FetchedAt = time.GetUtcNow() } : entry;
    }

    private static bool HasData(UsageEntry entry) => entry.Windows.Count > 0 || entry.Balance is not null;

    private static UsageEntry Entry(string key, UsageMeterOptions meter)
    {
        var name = string.IsNullOrWhiteSpace(meter.Name) ? key : meter.Name.Trim();
        var shortName = string.IsNullOrWhiteSpace(meter.Short)
            ? name[..Math.Min(8, name.Length)].TrimEnd()
            : meter.Short.Trim();
        return new UsageEntry(
            "meter-" + Slug(key), name, shortName, "letter", ColorOf(meter.Color), "custom",
            Active: true, Checking: false, Blocked: false,
            Windows: [], Balance: null, Breakdown: [], Workers: [], FetchedAt: null, Error: null, Note: null);
    }

    private static string ColorOf(string? color) =>
        color is { Length: 7 } && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit) ? color : DefaultColor;

    private static char Unaccent(char c)
    {
        const string accented = "áàâãäåéèêëíìîïóòôõöúùûüçñ";
        const string plain = "aaaaaaeeeeiiiiooooouuuucn";
        var i = accented.IndexOf(c);
        return i < 0 ? c : plain[i];
    }

    private static string Slug(string name)
    {
        var slug = new StringBuilder();
        // The server runs with invariant globalization, where Normalize does not decompose accents.
        foreach (var raw in name.ToLowerInvariant())
        {
            var c = Unaccent(raw);
            if (char.IsAsciiLetterOrDigit(c))
                slug.Append(char.ToLowerInvariant(c));
            else if (slug.Length > 0 && slug[^1] != '-')
                slug.Append('-');
        }

        var text = slug.ToString().TrimEnd('-');
        return text.Length > 0 ? text : "sem-nome";
    }

    private static (IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, string? Error) Failure(string error) =>
        ([], null, error);

    private async Task<(IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, string? Error)> ReadHttpAsync(
        UsageMeterOptions meter, CancellationToken ct)
    {
        if (!Uri.TryCreate(meter.Url, UriKind.Absolute, out var uri))
            return Failure("Informe um endereço válido para o medidor.");
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            return Failure("O endereço precisa usar https (http só em loopback).");

        string? key = null;
        if (!string.IsNullOrWhiteSpace(meter.ApiKeyVariable))
        {
            key = _environment(meter.ApiKeyVariable);
            if (string.IsNullOrEmpty(key))
                return Failure($"A variável de ambiente {meter.ApiKeyVariable} não está definida.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeoutOf(meter));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (key is not null)
            {
                var value = meter.KeyPrefix + key;
                if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0
                    || !request.Headers.TryAddWithoutValidation(meter.KeyHeader ?? "", value))
                    return Failure("O cabeçalho configurado para a chave é inválido.");
            }

            using var response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Failure($"O servidor respondeu HTTP {(int)response.StatusCode}.");

            var body = await ReadBodyAsync(response.Content, timeout.Token).ConfigureAwait(false);
            return body is null ? Failure("A resposta passa de 1 MB.") : ParseHttp(body, meter);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failure("O servidor demorou demais para responder.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Exception messages may quote the URL or a header value, so none is repeated.
            return Failure("Não foi possível ler a resposta do servidor.");
        }
    }

    /// <summary>The body as text, or null when it is larger than the limit.</summary>
    private static async Task<string?> ReadBodyAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxLength)
            return null;

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxLength)
                return null;
            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private async Task<(IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, string? Error)> ReadCommandAsync(
        UsageMeterOptions meter, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(meter.Executable))
            return Failure("Informe o executável do medidor.");
        if (ExecutableResolver.Resolve(meter.Executable) is not { } exe)
            return Failure($"Executável '{meter.Executable}' não encontrado no PATH.");

        var stdout = new StringBuilder();
        var tooLarge = false;
        ProcessResult result;
        try
        {
            Directory.CreateDirectory(workingDirectory);
            var spec = new ProcessSpec
            {
                FileName = exe,
                Arguments = meter.Arguments ?? [],
                WorkingDirectory = workingDirectory,
                StandardInput = "",
            };
            result = await ProcessRunner.RunAsync(
                spec,
                line =>
                {
                    if (line.Stream != OutputStream.StdOut || tooLarge)
                        return ValueTask.CompletedTask;
                    if (stdout.Length + line.Text.Length > MaxLength)
                        tooLarge = true;
                    else
                        stdout.AppendLine(line.Text);
                    return ValueTask.CompletedTask;
                },
                TimeoutOf(meter),
                ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Failure("Não foi possível executar o comando.");
        }

        ct.ThrowIfCancellationRequested();
        if (result.TimedOut)
            return Failure("O comando demorou demais para responder.");
        if (result.ExitCode != 0)
            return Failure($"O comando terminou com o código {result.ExitCode}.");
        return tooLarge ? Failure("A saída do comando passa de 1 MB.") : ParseCommand(stdout.ToString());
    }

    private static TimeSpan TimeoutOf(UsageMeterOptions meter) => TimeSpan.FromSeconds(Math.Clamp(meter.TimeoutSeconds, 1, 120));

    /// <summary>Reads the configured fields of an HTTP response into one window, or into a balance when there is no limit.</summary>
    public static (IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, string? Error) ParseHttp(string body, UsageMeterOptions meter)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return Failure("A resposta não é um JSON válido.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            var percent = Number(Find(root, meter.UsedPercentPath));
            var used = Number(Find(root, meter.UsedPath));
            var remaining = Number(Find(root, meter.RemainingPath));
            var limit = Number(Find(root, meter.LimitPath)) ?? meter.Limit;
            if (limit <= 0)
                limit = null;

            // In double: a ratio or a sum of two large decimals could overflow.
            double? usedPercent = (percent, used, limit, remaining) switch
            {
                ({ } p, _, _, _) => (double)p,
                (_, { } u, { } l, _) => (double)u / (double)l * 100,
                (_, _, { } l, { } r) => ((double)l - (double)r) / (double)l * 100,
                (_, { } u, _, { } r) when (double)u + (double)r > 0 => (double)u / ((double)u + (double)r) * 100,
                _ => null,
            };

            if (usedPercent is { } value)
            {
                var window = new UsageWindow(
                    string.IsNullOrWhiteSpace(meter.WindowLabel) ? "Uso" : meter.WindowLabel,
                    Math.Clamp(value, 0, 100), Date(Find(root, meter.ResetsAtPath)));
                return ([window], null, null);
            }

            if (limit is null && remaining is { } left)
                return ([], new UsageAmount("Saldo", left, meter.Currency ?? ""), null);
            if (limit is null && used is { } spent)
                return ([], new UsageAmount("Gasto", spent, meter.Currency ?? ""), null);
            return Failure(NothingFound);
        }
    }

    /// <summary>Reads the JSON object printed by a meter command.</summary>
    public static (IReadOnlyList<UsageWindow> Windows, UsageAmount? Balance, string? Error) ParseCommand(string output)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(output.Trim());
        }
        catch (JsonException)
        {
            return Failure("O comando não respondeu em JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Failure("O comando não respondeu um objeto JSON.");

            var windows = new List<UsageWindow>();
            if (root.TryGetProperty("windows", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (Number(Property(item, "usedPercent")) is not { } percent)
                        continue;
                    var label = Text(Property(item, "label"));
                    windows.Add(new UsageWindow(
                        string.IsNullOrWhiteSpace(label) ? "Uso" : label,
                        Math.Clamp((double)percent, 0, 100), Date(Property(item, "resetsAt"))));
                }
            }

            UsageAmount? balance = null;
            if (Property(root, "balance") is { } b && Number(Property(b, "amount")) is { } amount)
                balance = new UsageAmount("Saldo", amount, Text(Property(b, "currency")) ?? "");

            var error = Text(Property(root, "error"));
            if (string.IsNullOrWhiteSpace(error))
                error = null;
            if (windows.Count == 0 && balance is null && error is null)
                return Failure("O comando não informou janelas, saldo nem erro.");
            return (windows, balance, error);
        }
    }

    private static JsonElement? Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : null;

    /// <summary>Follows a dotted path; a numeric segment is an index when the current value is a list.</summary>
    private static JsonElement? Find(JsonElement root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var current = root;
        foreach (var segment in path.Trim().Split('.'))
        {
            if (current.ValueKind == JsonValueKind.Array)
            {
                if (!int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || index >= current.GetArrayLength())
                    return null;
                current = current[index];
            }
            else if (Property(current, segment) is { } next)
            {
                current = next;
            }
            else
            {
                return null;
            }
        }

        return current;
    }

    private static string? Text(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    private static decimal? Number(JsonElement? value) => value switch
    {
        { ValueKind: JsonValueKind.Number } n when n.TryGetDecimal(out var number) => number,
        { ValueKind: JsonValueKind.String } s
            when decimal.TryParse(s.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) => number,
        _ => null,
    };

    private static DateTimeOffset? Date(JsonElement? value)
    {
        if (Number(value) is { } number)
        {
            // Unix time: from 10^11 on it can only be milliseconds (10^11 seconds is past the year 5000).
            if (number <= 0)
                return null;
            var milliseconds = number < 100_000_000_000m ? number * 1000 : number;
            return milliseconds <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds)
                : null;
        }

        return DateTimeOffset.TryParse(Text(value), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;
    }
}
