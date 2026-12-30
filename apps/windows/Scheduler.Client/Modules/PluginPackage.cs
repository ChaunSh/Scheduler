using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Scheduler.Client.Modules;

// Optional sources (for example a future catalog) provide bytes only. All sources share
// validation, permission review, version checks and the same explicit install operation.
public interface IPluginSource
{
    Task<PluginPackage> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed class LocalPluginSource(string path) : IPluginSource
{
    public async Task<PluginPackage> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is <= 0 or > PluginPackage.MaxBytes) throw new PluginException("Size");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return PluginPackage.Read(bytes);
    }
}

public sealed class PluginPackage
{
    public const int MaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly byte[] _content;
    public PluginManifest Manifest { get; }
    public string Id => Manifest.Id;
    public string Digest { get; }
    public bool IsBundled { get; }
    public bool HasScript => Script is not null;
    internal string? Script { get; }
    internal ReadOnlySpan<byte> Bytes => _content;

    private PluginPackage(byte[] content, PluginManifest manifest, string? script, bool bundled)
    {
        _content = content;
        Manifest = manifest;
        Script = script;
        IsBundled = bundled;
        Digest = Convert.ToHexStringLower(SHA256.HashData(content));
    }

    public static PluginPackage Read(ReadOnlySpan<byte> content) => Parse(content, false);

    internal static PluginPackage Parse(ReadOnlySpan<byte> content, bool bundled)
    {
        if (content.Length is <= 0 or > MaxBytes) throw new PluginException("Size");
        try
        {
            var bytes = content.ToArray();
            string? manifest = null;
            string? script = null;
            if (content.StartsWith("PK"u8))
            {
                using var stream = new MemoryStream(bytes, false);
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                if (archive.Entries.Count is < 1 or > 2) throw new PluginException("Archive");
                foreach (var entry in archive.Entries)
                {
                    switch (entry.FullName)
                    {
                        case "plugin.json" when manifest == null: manifest = ReadEntry(entry, 96 * 1024); break;
                        case "main.js" when script == null: script = ReadEntry(entry, 256 * 1024); break;
                        default: throw new PluginException("Archive");
                    }
                }
            }
            else if (content.Length <= 96 * 1024)
            {
                manifest = Utf8.GetString(bytes).TrimStart('\uFEFF');
            }
            else throw new PluginException("Size");

            if (manifest == null) throw new PluginException("Archive");
            if (script is not null && (string.IsNullOrWhiteSpace(script) || script.Contains('\0')))
                throw new PluginException("Script");
            var definition = JsonSerializer.Deserialize<PluginManifest>(manifest, PluginSchema.Json)
                ?? throw new PluginException("Manifest");
            PluginSchema.Validate(definition, bundled, script != null);
            return new PluginPackage(bytes, definition, script, bundled);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or IOException or
            NotSupportedException or ArgumentException or OverflowException)
        {
            throw new PluginException("Manifest", e);
        }
    }

    private static string ReadEntry(ZipArchiveEntry entry, int max)
    {
        if (entry.Length <= 0 || entry.Length > max || entry.IsEncrypted) throw new PluginException("Size");
        using var input = entry.Open();
        var result = new byte[(int)entry.Length];
        input.ReadExactly(result);
        if (input.ReadByte() != -1) throw new PluginException("Size");
        return Utf8.GetString(result).TrimStart('\uFEFF');
    }

    internal static IReadOnlyList<PluginPackage> Bundled { get; } = ReadBundled();

    private static List<PluginPackage> ReadBundled()
    {
        var assembly = typeof(PluginPackage).Assembly;
        var list = new List<PluginPackage>();
        foreach (string name in assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("Scheduler.Modules.", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var input = assembly.GetManifestResourceStream(name)!;
            using var stream = new MemoryStream();
            input.CopyTo(stream);
            list.Add(Parse(stream.ToArray(), true));
        }
        return list;
    }
}
