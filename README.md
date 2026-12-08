# logy

A small floating Windows window that shows the commit graphs of several git repos side by side,
with one-click **Fetch**, **Pull** (fast-forward only) and **Push** per repo.

- Lists the repos directly under a root folder (default `%USERPROFILE%\git`, changeable in Settings).
- **+** on the right edge adds a repo panel; **x** closes it.
- Click a commit to see its full message and changed files.
- Accent colour (white by default) and tree colours (presets, Random, Custom) in Settings.
- Runs your own `git.exe`, so GitHub and CodeCommit (`git-remote-codecommit`) remotes work as in a terminal.
- Nothing runs in the background: closing the window quits logy.

## Asana tickets

Set **Settings → Asana portfolio** to the portfolio's link (several links may be listed). Every
project in it whose description says `Key prefix IBOT` holds the `IBOT-n` tickets, so each repo has
its own project. Tickets are Asana tasks named `[KEY] title`, and each project's board columns are the
workflow (Backlog, To Do, In Progress, In Review, Done). A single board link also works. Moving a
ticket to Done also marks it complete.

- A commit line `asana: DEMO-2` or `closes: DEMO-4` shows ticket chips in the commit details.
  Click a chip to open the ticket. **Send to Asana** comments the commit, with a link to its
  CodeCommit or GitHub page, and moves `asana:` tickets to In Progress and `closes:` tickets to In Review.
  Sent commits are kept in `.git/asana-posted`, so each commit is sent once.
- Creating a pull request offers to move its tickets to In Review; merging offers Done. Keys come from
  the PR title, description and the commits it brings. Tickets only move right, never back.
- **Board** in a repo header opens a window with the repo's tree on the left and its Asana board
  (`repo: <folder name>` in the portfolio) in the main area. Drag a commit from the tree onto a card to
  link it: logy comments the commit, with its link, on that ticket. Drag a card to another column to
  move it (into Done marks it complete, out of Done reopens it). Click a card to open it in Asana.
  Columns are coloured by status and share the window width.
  The board loads on open and on refresh only.
- logy talks to Asana through enterprise-asana-mcp (Midway login, no token in logy). The server starts
  for each click and stops after it. Default command: `wsl.exe -d AmazonWSL -- bash -ic enterprise-asana-mcp`
  (the WSL toolbox server; the Windows copy fails its Midway step). If it says the Midway login expired,
  run `mwinit` in WSL.

Design: `docs/designs/2026-11-09-logy-v0.1.md`.

## Build

```
dotnet build logy.sln -c Release
dotnet test logy.sln -c Release --no-build
```

The exe is `src/logy/bin/Release/net8.0-windows10.0.19041.0/logy.exe` (needs the .NET 8 Desktop Runtime).

## Release

Push a tag `vX.Y.Z`. `.github/workflows/release.yml` builds, packs a Velopack installer and
publishes the GitHub Release `logy X.Y.Z` with `logy-win-Setup.exe` and `logy-win-Portable.zip`.
Installed copies check for updates once at startup.

## Icons

`python tools/make_icon.py` regenerates `src/logy/app.ico` and the previews in `design/`.
