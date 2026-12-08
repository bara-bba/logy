namespace Logy;

/// <summary>A commit dragged from a repo tree onto a board card.</summary>
public sealed record CommitDrag(string Repo, string GitDir, string Hash, string ShortHash, string Subject, string Author, string? Url, string Host)
{
    public const string Format = "logy/commit";
}
