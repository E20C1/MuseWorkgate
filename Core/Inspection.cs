using System.Text.Json;
using System.Security.Cryptography;

namespace Muse;

public sealed record Summary(string Status, int Added = 0, int Removed = 0,
    int Changed = 0, long? Line = null, long? Column = null);
public sealed record Report(Summary Result, string LocalDetail = "");

public static class Inspection
{
    public const int MaxFile = 1024 * 1024;
    public const int MaxRequest = 256 * 1024;
    public const string Demo = """{"mode":"debug","retries":2,"trace":true}""";
    public const string Example = """{"mode":"release","retries":2,"region":"east"}""";

    public static JsonDocument Parse(byte[] data, CancellationToken token)
    {
        var doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 64 });
        try
        {
            Verify(doc.RootElement, token);
            return doc;
        }
        catch { doc.Dispose(); throw; }
    }

    private static void Verify(JsonElement item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (item.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("DUPLICATE_KEY");
                Verify(property.Value, token);
            }
        }
        else if (item.ValueKind == JsonValueKind.Array)
            foreach (var child in item.EnumerateArray()) Verify(child, token);
        else if (item.ValueKind == JsonValueKind.String) _ = item.GetString();
    }

    public static Report Inspect(byte[] original, byte[]? proposal, CancellationToken token)
    {
        if (original.Length > MaxFile || proposal?.Length > MaxRequest)
            return new(new("TOO_LARGE"));
        bool candidate = false;
        try
        {
            using var before = Parse(original, token);
            if (proposal is null) return new(new("VALID"));
            candidate = true;
            using var after = Parse(proposal, token);
            if (before.RootElement.ValueKind != JsonValueKind.Object ||
                after.RootElement.ValueKind != JsonValueKind.Object) return new(new("OBJECT_REQUIRED"));

            var old = before.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            var lines = new List<string>();
            int added = 0, removed = 0, changed = 0;
            void Add(string label, string name)
            {
                if (lines.Count < 40)
                {
                    var key = JsonSerializer.Serialize(name);
                    lines.Add(label + "   " + (key.Length > 80 ? key[..80] + "…" : key));
                }
            }
            foreach (var p in after.RootElement.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                if (!old.Remove(p.Name, out var prior)) { added++; Add("追加", p.Name); }
                else if (!JsonElement.DeepEquals(prior, p.Value)) { changed++; Add("変更", p.Name); }
            }
            foreach (var name in old.Keys) { token.ThrowIfCancellationRequested(); removed++; Add("削除", name); }
            if (added + changed + removed > 40) lines.Add("… 先頭40件のみ表示");
            return new(new("PREVIEW", added, removed, changed), string.Join("\n", lines));
        }
        catch (JsonException e)
        {
            return new(new(candidate ? "INVALID_CANDIDATE" : "INVALID_JSON",
                Line: e.LineNumber + 1, Column: e.BytePositionInLine + 1));
        }
        catch (InvalidDataException) { return new(new(candidate ? "CANDIDATE_DUPLICATE" : "DUPLICATE_KEY")); }
        catch (InvalidOperationException) { return new(new("INVALID_JSON")); }
    }
}

public sealed class Target
{
    public string Label { get; }
    private readonly byte[]? digest;
    private Target(string label, byte[]? digest) => (Label, this.digest) = (label, digest);
    public static Target Demo => new("サンプル設定.json", null);
    public static Target Select(string path) => new(path, SHA256.HashData(Read(path)));

    public byte[] Snapshot()
    {
        if (digest is null) return System.Text.Encoding.UTF8.GetBytes(Inspection.Demo);
        var content = Read(Label);
        if (!SHA256.HashData(content).SequenceEqual(digest)) throw new IOException("TARGET_CHANGED");
        return content;
    }

    private static byte[] Read(string path)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path) ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path.AsSpan(2).Contains(':') ||
            !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed) throw new IOException("INVALID_TARGET");
        var canonical = Path.GetFullPath(path);
        for (string? item = canonical; item != null; item = Path.GetDirectoryName(item))
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) throw new IOException("LINK");
        using var input = File.OpenRead(canonical);
        var resolved = new System.Text.StringBuilder(32768);
        uint n = GetFinalPathNameByHandle(input.SafeFileHandle, resolved, (uint)resolved.Capacity, 0);
        if (n == 0 || n >= resolved.Capacity ||
            !string.Equals(resolved.ToString(), @"\\?\" + canonical, StringComparison.OrdinalIgnoreCase))
            throw new IOException("INVALID_TARGET");
        if (input.Length > Inspection.MaxFile) throw new IOException("TOO_LARGE");
        byte[] content = new byte[input.Length];
        input.ReadExactly(content);
        return content;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        System.Text.StringBuilder name, uint size, uint flags);
}
