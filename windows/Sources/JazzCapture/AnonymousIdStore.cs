using System.IO;
using JazzCaptureCore;

namespace JazzCapture;

/// <summary>
/// The random ID of anonymous recordings for this Windows profile, in the profile's Jazz folder.
/// Created at the first anonymous capture and kept for every later one, so all recordings of this
/// profile stay linked to one ID.
/// </summary>
internal sealed class AnonymousIdStore
{
    internal const string FileName = "anonymous-id.txt";

    private readonly object _gate = new();
    private readonly string _path;
    private string? _id;

    internal AnonymousIdStore(string profileDirectory) => _path = Path.Combine(profileDirectory, FileName);

    /// <summary>The stored ID, or null when this profile has none yet. Never creates one.</summary>
    internal string? Read()
    {
        lock (_gate)
        {
            return _id ??= ReadFile();
        }
    }

    /// <summary>
    /// The stored ID, or a new one that is stored now. When the file cannot be written, the new ID
    /// is used for the rest of this run and the next run creates another one.
    /// </summary>
    internal string ReadOrCreate()
    {
        lock (_gate)
        {
            if ((_id ??= ReadFile()) is { } existing) return existing;
            string created = AnonymousRecordingId.Create();
            Write(created);
            _id = created;
            return created;
        }
    }

    private string? ReadFile()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            string value = File.ReadAllText(_path).Trim();
            return AnonymousRecordingId.IsValid(value) ? value : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Write(string id)
    {
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temporary, id);
            File.Move(temporary, _path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}
