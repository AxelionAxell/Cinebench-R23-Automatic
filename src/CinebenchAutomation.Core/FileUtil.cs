using System.Text;

namespace CinebenchAutomation.Core;

public static class FileUtil
{
    /// <summary>Write to a temp file then replace, so a crash never leaves a half-written file.</summary>
    public static void WriteAllTextAtomic(string path, string content)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Make a string safe to use as a folder name.</summary>
    public static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
            sb.Append(invalid.Contains(c) ? '_' : c);
        string result = sb.ToString().Trim('.', ' ');
        return result.Length == 0 ? "Device" : result;
    }
}
