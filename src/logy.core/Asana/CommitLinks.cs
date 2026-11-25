using Logy.Core.Pulls;
using Logy.Core.Repos;

namespace Logy.Core.Asana;

/// <summary>Web pages for a commit on its host, so an Asana comment can link straight to it.</summary>
public static class CommitLinks
{
    /// <summary>CodeCommit console or GitHub commit page; null for local-only or unknown remotes.</summary>
    public static string? CommitUrl(PullSource? source, string hash)
    {
        if (source is null || string.IsNullOrWhiteSpace(hash))
        {
            return null;
        }

        return source.Kind switch
        {
            RemoteKind.GitHub =>
                $"https://github.com/{Uri.EscapeDataString(source.Owner)}/{Uri.EscapeDataString(source.Name)}/commit/{hash}",
            RemoteKind.CodeCommit =>
                $"https://{RegionOf(source)}.console.aws.amazon.com/codesuite/codecommit/repositories/{Uri.EscapeDataString(source.Name)}/commit/{hash}?region={RegionOf(source)}",
            _ => null,
        };
    }

    /// <summary>Region of a CodeCommit remote; eu-west-1 when the URL has none (same default as the pull request client).</summary>
    public static string RegionOf(PullSource source) => string.IsNullOrEmpty(source.Region) ? "eu-west-1" : source.Region;

    /// <summary>"CodeCommit" / "GitHub" / "git", for comment text.</summary>
    public static string HostName(PullSource? source) => source?.Kind switch
    {
        RemoteKind.CodeCommit => "CodeCommit",
        RemoteKind.GitHub => "GitHub",
        _ => "git",
    };
}
