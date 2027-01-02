using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using JazzCaptureCore;

namespace JazzCapture;

/// <summary>
/// Durable installation and source identities for archive import receipts on Windows.
/// Mirrors the macOS <c>CaptureIdentityStore</c> fields used by disk import, without actor
/// resolution or cross-process leases.
/// </summary>
internal sealed class CaptureImportIdentityStore
{
    private const int SchemaVersion = 1;
    private const string DirectoryName = ".capture-identity";
    private const string FileName = "identity.json";
    private const string WindowsNativeSourceKind = "windows.native";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly object _gate = new();
    private readonly string _path;

    internal CaptureImportIdentityStore(string captureRoot) =>
        _path = Path.Combine(captureRoot, DirectoryName, FileName);

    /// <summary>The one origin id for this Jazz installation under <paramref name="captureRoot"/>.</summary>
    internal CaptureInstallationIdentity LoadOrCreate()
    {
        lock (_gate)
        {
            Document document = ReadOrCreateDocument();
            return document.Installation;
        }
    }

    /// <summary>Stable source id for the Windows native producer adapter.</summary>
    internal CaptureSourceIdentity NativeSource() => Source(WindowsNativeSourceKind);

    internal CaptureSourceIdentity Source(string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        lock (_gate)
        {
            Document document = ReadOrCreateDocument();
            CaptureSourceIdentity? existing = document.Sources.FirstOrDefault(entry => entry.Kind == kind);
            if (existing is not null)
            {
                return existing;
            }

            string createdAt = Timestamps.IsoMillisUtc(DateTimeOffset.UtcNow);
            var source = new CaptureSourceIdentity(
                Identifiers.Prefixed("src"),
                kind,
                createdAt);
            document.Sources.Add(source);
            document.Sources.Sort((left, right) => string.Compare(left.Kind, right.Kind, StringComparison.Ordinal));
            Write(document);
            return source;
        }
    }

    private Document ReadOrCreateDocument()
    {
        if (!File.Exists(_path))
        {
            string createdAt = Timestamps.IsoMillisUtc(DateTimeOffset.UtcNow);
            var created = new Document
            {
                SchemaVersion = SchemaVersion,
                Installation = new CaptureInstallationIdentity(Identifiers.Prefixed("origin"), createdAt),
                Sources = new List<CaptureSourceIdentity>(),
            };
            Write(created);
            return created;
        }

        try
        {
            string json = File.ReadAllText(_path);
            Document? document = JsonSerializer.Deserialize<Document>(json, JsonOptions);
            if (document is null
                || document.SchemaVersion != SchemaVersion
                || string.IsNullOrWhiteSpace(document.Installation.OriginId))
            {
                throw new InvalidDataException("capture identity document is corrupt");
            }

            document.Sources ??= new List<CaptureSourceIdentity>();
            return document;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("capture identity document could not be read", exception);
        }
    }

    private void Write(Document document)
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(document, JsonOptions));
            File.Move(temporary, _path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("capture identity document could not be written", exception);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    internal sealed record CaptureInstallationIdentity(string OriginId, string CreatedAt);

    internal sealed record CaptureSourceIdentity(string SourceId, string Kind, string CreatedAt);

    private sealed class Document
    {
        public int SchemaVersion { get; set; }

        public CaptureInstallationIdentity Installation { get; set; } = null!;

        public List<CaptureSourceIdentity> Sources { get; set; } = new();
    }
}