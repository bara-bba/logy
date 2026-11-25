namespace Logy.Core.Asana;

/// <summary>
/// Commits already sent to Asana, one full hash per line in <c>&lt;git dir&gt;/asana-posted</c>.
/// Same file as the asana-demo sync script, so a commit is never posted twice by either.
/// </summary>
public static class PostedCommits
{
    public const string FileName = "asana-posted";

    public static HashSet<string> Load(string gitDir)
    {
        var path = Path.Combine(gitDir, FileName);
        try
        {
            return File.Exists(path)
                ? File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static void Add(string gitDir, string hash)
    {
        var set = Load(gitDir);
        if (set.Add(hash))
        {
            File.WriteAllLines(Path.Combine(gitDir, FileName), set.OrderBy(h => h, StringComparer.Ordinal));
        }
    }
}
