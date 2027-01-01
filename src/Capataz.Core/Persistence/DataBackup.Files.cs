using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Core.Config;

namespace Capataz.Core.Persistence;

public sealed partial class DataBackup
{
    private static bool Excluded(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower is "remote-token" or "fleet-token" or "credentials" or "credentials.json" or "secrets.json"
            or ".env" or ".ssh" or ".gnupg" or "id_rsa" or "id_dsa" or "id_ecdsa" or "id_ed25519"
            or "keys" or "keys.json" or "key" or "key.json" or "backups" or ".cache" or ".git-credentials"
            or "api-key" or "api-key.txt" or "private-key" or "private-key.json" or ".npmrc" or ".netrc"
            || lower.StartsWith(".env.", StringComparison.Ordinal)
            // Only hashes, but an old copy would bring back an access already revoked.
            || lower.StartsWith("remote-grants.", StringComparison.Ordinal)
            || lower.StartsWith("remote-token.", StringComparison.Ordinal) || lower.StartsWith("fleet-token.", StringComparison.Ordinal)
            || Path.GetExtension(lower) is ".key" or ".pem" or ".pfx" or ".p12" or ".ppk" or ".jks" or ".keystore"
                or ".kdbx" or ".p8" or ".snk" or ".lock";
    }

    private void AddTree(ZipArchive zip, BackupManifest manifest, string name, List<string>? retained)
    {
        var path = Path.Combine(_root, name);
        string[]? children;
        try
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                manifest.Skipped.Add(name);
                return;
            }
            children = attributes.HasFlag(FileAttributes.Directory) ? Directory.GetFileSystemEntries(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            manifest.Skipped.Add(name);
            return;
        }
        if (children is null)
        {
            AddDocument(zip, manifest, name);
            return;
        }
        foreach (var child in children)
        {
            var leaf = Path.GetFileName(child);
            var relative = name + "/" + leaf;
            if (Excluded(leaf)) retained?.Add(relative);
            else AddTree(zip, manifest, relative, retained);
        }
    }

    private void AddDocument(ZipArchive zip, BackupManifest manifest, string name)
    {
        var path = Path.Combine(_root, name);
        FileStream input;
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            {
                manifest.Skipped.Add(name);
                return;
            }
            input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            manifest.Skipped.Add(name);
            return;
        }
        using (input)
        {
            // A ZIP entry cannot be removed in Create mode. Finish reading before opening the
            // entry, so a byte-range lock encountered mid-read cannot leave a partial entry.
            if (name != Config)
            {
                using Stream snapshot = input.Length <= 1024 * 1024
                    ? new MemoryStream((int)input.Length)
                    : new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
                        FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
                if (!ReadSnapshot(input, snapshot))
                {
                    manifest.Skipped.Add(name);
                    return;
                }
                snapshot.Position = 0;
                AddStream(zip, manifest, name, snapshot);
                return;
            }
            using var reader = new StreamReader(input);
            string text;
            try { text = reader.ReadToEnd(); }
            catch (IOException)
            {
                manifest.Skipped.Add(name);
                return;
            }
            var config = ParseConfig(text);
            VisitSecrets(config, "", (parent, key, dotted) =>
            {
                parent.Remove(key);
                manifest.OmittedSecrets.Add(dotted);
            });
            using var clean = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(config, Json));
            AddStream(zip, manifest, name, clean);
        }
    }

    private static bool ReadSnapshot(Stream input, Stream output)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (true)
            {
                int count;
                try { count = input.Read(buffer); }
                catch (IOException) { return false; }
                if (count == 0) return true;
                output.Write(buffer, 0, count);
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static JsonObject ParseConfig(string text) =>
        JsonNode.Parse(text, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })
            as JsonObject ?? throw new InvalidDataException();

    private static void VisitSecrets(JsonNode? node, string path, Action<JsonObject, string, string> visit)
    {
        if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; ++i)
                VisitSecrets(array[i], $"{path}.{i}", visit);
        }
        if (node is not JsonObject obj) return;
        foreach (var (key, value) in obj.ToArray())
        {
            var child = path.Length == 0 ? key : path + "." + key;
            var dotted = child.Replace(':', '.');
            if (dotted.StartsWith("Capataz.", StringComparison.OrdinalIgnoreCase))
                dotted = dotted["Capataz.".Length..];
            if (ConfigSchema.IsSecretPath(dotted))
                visit(obj, key, dotted);
            else
                VisitSecrets(value, child, visit);
        }
    }

    private void PreserveSecrets(string stage, BackupManifest manifest)
    {
        var target = Path.Combine(stage, Config);
        var current = Path.Combine(_root, Config);
        if (!File.Exists(target) || !File.Exists(current) || manifest.OmittedSecrets.Count == 0) return;
        var config = ParseConfig(File.ReadAllText(target));
        var original = ParseConfig(File.ReadAllText(current));
        var omitted = manifest.OmittedSecrets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        VisitSecrets(original, "", (parent, key, path) =>
        {
            if (!omitted.Contains(path)) return;
            // Follow the real JSON ancestry, including array indexes and keys containing dots.
            var segments = new Stack<JsonNode>();
            for (var p = (JsonNode)parent; p.Parent != null; p = p.Parent) segments.Push(p);
            JsonNode? dest = config;
            foreach (var part in segments)
            {
                if (part.Parent is JsonArray)
                {
                    var index = part.GetElementIndex();
                    dest = dest is JsonArray items && index < items.Count ? items[index] : null;
                }
                else
                    dest = (dest as JsonObject)?[part.GetPropertyName()];
            }
            if (dest is JsonObject obj) obj[key] = parent[key]?.DeepClone();
        });
        File.WriteAllText(target, config.ToJsonString(Json));
    }
}
