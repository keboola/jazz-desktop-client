using System.IO;

namespace JazzCapture;

/// <summary>
/// The Entra ID account name of the last token, in the profile of the Windows user. A capture that
/// starts at launch, before Windows gives the first token of this run, reads the name from here.
/// </summary>
internal sealed class EntraUserStore
{
    internal const string FileName = "entra-user.txt";

    private readonly string _path;

    internal EntraUserStore(string profileDirectory) => _path = Path.Combine(profileDirectory, FileName);

    /// <returns>The stored account name, or <see langword="null"/> when there is none or the file cannot be read.</returns>
    internal string? Read()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            string name = File.ReadAllText(_path).Trim();
            return name.Length == 0 ? null : name;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Stores the name. A failed write is ignored: the next token writes it again.</summary>
    internal void Write(string accountName)
    {
        string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(temporary, accountName.Trim());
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
