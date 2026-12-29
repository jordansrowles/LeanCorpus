using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using LibGit2Sharp;
using Microsoft.Extensions.FileSystemGlobbing;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Reporting;

internal sealed partial class ReportService
{
    private async Task<GitHistory> ReadGitHistoryAsync(GitCommandContext git, CancellationToken cancellationToken)
    {
        var output = await git.ReadTextAsync(["log", "--numstat", "-M", "-z", "--format=%x01%cI"], cancellationToken).ConfigureAwait(false);
        var files = new Dictionary<string, FileHistory>(StringComparer.Ordinal);
        var coChange = new Dictionary<FilePair, int>();
        var commitDates = new List<DateTimeOffset>();
        var currentPaths = new List<string>();
        var currentDate = DateTimeOffset.MinValue;
        var recent = false;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RecentWindowDays);

        var records = output.Split('\0');
        for (var index = 0; index < records.Length; index++)
        {
            var value = records[index];
            if (value.Length == 0)
            {
                continue;
            }
            var marker = value.IndexOf('\u0001');
            if (marker >= 0)
            {
                AddCoChange(currentPaths, coChange);
                currentPaths.Clear();
                currentDate = DateTimeOffset.Parse(value[(marker + 1)..].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
                recent = currentDate >= cutoff;
                commitDates.Add(currentDate);
                continue;
            }

            value = value.TrimStart('\r', '\n');
            var firstSeparator = value.IndexOf('\t');
            var secondSeparator = firstSeparator < 0 ? -1 : value.IndexOf('\t', firstSeparator + 1);
            if (firstSeparator < 0 || secondSeparator < 0)
            {
                continue;
            }
            var added = value[..firstSeparator];
            var deleted = value[(firstSeparator + 1)..secondSeparator];
            var path = value[(secondSeparator + 1)..];
            if (path.Length == 0 && index + 2 < records.Length)
            {
                index++;
                index++;
                path = records[index];
            }
            if (path.Length == 0)
            {
                continue;
            }
            currentPaths.Add(path);
            if (!files.TryGetValue(path, out var entry))
            {
                entry = new FileHistory { First = currentDate, Last = currentDate };
                files.Add(path, entry);
            }
            entry.Count++;
            entry.First = currentDate;
            if (int.TryParse(added, NumberStyles.None, CultureInfo.InvariantCulture, out var additions))
            {
                entry.Added += additions;
            }
            if (int.TryParse(deleted, NumberStyles.None, CultureInfo.InvariantCulture, out var deletions))
            {
                entry.Deleted += deletions;
            }
            if (recent)
            {
                entry.Recent++;
            }
        }
        AddCoChange(currentPaths, coChange);

        var renameMap = await ReadRenameMapAsync(git, cancellationToken).ConfigureAwait(false);
        var tracked = (await git.ReadTextAsync(["ls-files", "-z"], cancellationToken).ConfigureAwait(false))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);
        var merged = new Dictionary<string, FileHistory>(StringComparer.Ordinal);
        foreach (var (path, value) in files)
        {
            var canonical = ResolveRename(path, renameMap);
            if (!tracked.Contains(canonical))
            {
                continue;
            }
            if (!merged.TryGetValue(canonical, out var target))
            {
                target = value.Clone();
                merged.Add(canonical, target);
            }
            else
            {
                target.Count += value.Count;
                target.Added += value.Added;
                target.Deleted += value.Deleted;
                target.Recent += value.Recent;
                target.First = target.First < value.First ? target.First : value.First;
                target.Last = target.Last > value.Last ? target.Last : value.Last;
            }
        }

        var filteredPairs = new Dictionary<FilePair, int>();
        foreach (var (pair, count) in coChange)
        {
            var left = ResolveRename(pair.Left, renameMap);
            var right = ResolveRename(pair.Right, renameMap);
            if (left == right || !tracked.Contains(left) || !tracked.Contains(right))
            {
                continue;
            }
            var normalized = FilePair.Create(left, right);
            filteredPairs[normalized] = filteredPairs.GetValueOrDefault(normalized) + count;
        }

        return new GitHistory(merged, commitDates, filteredPairs);
    }

    private async Task<IReadOnlyList<TrackedFile>> ReadTrackedFilesAsync(GitCommandContext git, CancellationToken cancellationToken)
    {
        var output = await git.ReadTextAsync(["ls-tree", "-r", "-z", "--format=%(objectsize)%x09%(path)", "HEAD"], cancellationToken).ConfigureAwait(false);
        var files = new List<TrackedFile>();
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = record.IndexOf('\t');
            if (separator <= 0 || !long.TryParse(record.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            {
                continue;
            }
            files.Add(new TrackedFile(record[(separator + 1)..], size));
        }
        return files;
    }

    private static GitRepositorySnapshot CreateRepositorySnapshot(LibGit2Sharp.Repository repository)
    {
        var status = repository.RetrieveStatus(new StatusOptions
            {
                IncludeUntracked = true,
                IncludeIgnored = false,
                RecurseUntrackedDirs = true
            })
            .Where(entry => entry.State != FileStatus.Unaltered)
            .Select(entry => new RepositoryStatusEntry(entry.FilePath, entry.State.ToString()))
            .OrderBy(entry => entry.Path, StringComparer.Ordinal)
            .ToArray();
        var branches = repository.Branches.Where(branch => !branch.IsRemote)
            .Select(branch => branch.FriendlyName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var tags = repository.Tags.Select(tag => tag.FriendlyName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
        return new GitRepositorySnapshot(repository.Head.Tip?.Sha, repository.Head.FriendlyName, status.Length > 0, status, branches, tags);
    }

    private static async Task<Dictionary<string, string>> ReadRenameMapAsync(GitCommandContext git, CancellationToken cancellationToken)
    {
        var output = await git.ReadTextAsync(["log", "--diff-filter=R", "--name-status", "-M", "--format=", "-z"], cancellationToken).ConfigureAwait(false);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var records = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index + 2 < records.Length; index++)
        {
            if (records[index].StartsWith("R", StringComparison.Ordinal))
            {
                renames[records[index + 1]] = records[index + 2];
                index += 2;
            }
        }
        return renames;
    }

    private static void AddCoChange(IReadOnlyList<string> paths, Dictionary<FilePair, int> pairs)
    {
        if (paths.Count < 2 || paths.Count > CoChangeMaximumFiles)
        {
            return;
        }
        for (var leftIndex = 0; leftIndex < paths.Count; leftIndex++)
        {
            for (var rightIndex = leftIndex + 1; rightIndex < paths.Count; rightIndex++)
            {
                var pair = FilePair.Create(paths[leftIndex], paths[rightIndex]);
                pairs[pair] = pairs.GetValueOrDefault(pair) + 1;
            }
        }
    }

    private static string ResolveRename(string path, IReadOnlyDictionary<string, string> renameMap)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = path;
        while (renameMap.TryGetValue(current, out var next) && seen.Add(current))
        {
            current = next;
        }
        return current;
    }

    private async Task<JsonObject> BuildGitReportAsync(GitRepositorySnapshot repository, GitCommandContext git, GitHistory history, int top, CancellationToken cancellationToken)
    {
        var dates = history.CommitDates;
        var dateRows = dates.GroupBy(date => date.ToString("yyyy-MM", CultureInfo.InvariantCulture), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new { Month = group.Key, Commits = group.Count() }).ToArray();

        var contributorLines = await git.ReadTextAsync(["log", "--format=%ae%x09%an"], cancellationToken).ConfigureAwait(false);
        var contributorsByEmail = new Dictionary<string, Contributor>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in contributorLines.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf('\t');
            var email = (separator < 0 ? line : line[..separator]).Trim();
            var name = (separator < 0 ? email : line[(separator + 1)..]).Trim();
            if (email.Length == 0)
            {
                continue;
            }
            if (!contributorsByEmail.TryGetValue(email, out var contributor))
            {
                contributorsByEmail[email] = new Contributor(email, name, 1);
            }
            else
            {
                contributorsByEmail[email] = contributor with { Name = name, Commits = contributor.Commits + 1 };
            }
        }
        var contributors = contributorsByEmail.Values.OrderByDescending(item => item.Commits)
            .ThenBy(item => item.Name, StringComparer.Ordinal).ThenBy(item => item.Email, StringComparer.Ordinal)
            .Take(top).ToArray();

        var subjects = (await git.ReadTextAsync(["log", "--format=%s"], cancellationToken).ConfigureAwait(false))
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var conventional = subjects.Count(subject => ConventionalPattern.IsMatch(subject));
        var coAuthorCount = (await git.ReadTextAsync(["log", "--grep=Co-authored-by", "--format=%h"], cancellationToken).ConfigureAwait(false))
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;
        var sourceChurn = history.Files.Where(pair => pair.Key.StartsWith("src/", StringComparison.Ordinal)).ToArray();
        var topAdded = sourceChurn.Select(pair => new { Path = pair.Key, Added = pair.Value.Added, Deleted = pair.Value.Deleted })
            .OrderByDescending(item => item.Added).ThenBy(item => item.Path, StringComparer.Ordinal).Take(top).ToArray();
        var topDeleted = sourceChurn.Select(pair => new { Path = pair.Key, Added = pair.Value.Added, Deleted = pair.Value.Deleted })
            .OrderByDescending(item => item.Deleted).ThenBy(item => item.Path, StringComparer.Ordinal).Take(top).ToArray();
        var recent = history.Files.Where(pair => pair.Value.Recent > 0)
            .Select(pair => new { Path = pair.Key, Recent = pair.Value.Recent })
            .OrderByDescending(item => item.Recent).ThenBy(item => item.Path, StringComparer.Ordinal).Take(top).ToArray();
        var countText = await git.ReadTextAsync(["rev-list", "--count", "HEAD"], cancellationToken).ConfigureAwait(false);
        var commitCount = int.TryParse(countText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : dates.Count;
        var isShallow = string.Equals((await git.ReadTextAsync(["rev-parse", "--is-shallow-repository"], cancellationToken).ConfigureAwait(false)).Trim(), "true", StringComparison.OrdinalIgnoreCase);
        var overview = new
        {
            Commits = commitCount,
            FirstCommit = dates.Count > 0 ? dates[^1].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "n/a",
            LastCommit = dates.Count > 0 ? dates[0].ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "n/a",
            Head = repository.Head,
            Branch = repository.Branch,
            BranchCount = repository.Branches.Length,
            TagCount = repository.Tags.Length,
            HistoryComplete = !isShallow,
            HistoryNote = isShallow ? "History is incomplete because this checkout is shallow." : null,
            RenameAnalysisNote = "File history follows Git similarity-based rename detection; rename attribution is approximate."
        };
        var hygiene = new
        {
            TotalSubjects = subjects.Length,
            Conventional = conventional,
            ConventionalPct = subjects.Length == 0 ? 0.0 : Math.Round(100.0 * conventional / subjects.Length, 1),
            CoAuthorCommits = coAuthorCount
        };
        var churn = new
        {
            TotalAdded = sourceChurn.Sum(pair => pair.Value.Added),
            TotalDeleted = sourceChurn.Sum(pair => pair.Value.Deleted),
            TopAdded = topAdded,
            TopDeleted = topDeleted
        };
        return ToJsonObject(new
        {
            Overview = overview,
            Branches = repository.Branches,
            Tags = repository.Tags,
            Status = new { Clean = !repository.Dirty, Entries = repository.Status },
            Contributors = contributors,
            Activity = dateRows,
            Hygiene = hygiene,
            Churn = churn,
            Recent = recent
        });
    }

    private static JsonObject BuildFileReport(GitHistory history, IReadOnlyList<TrackedFile> tree, string? pathPattern, int top)
    {
        var matcher = CreateMatcher(pathPattern);
        var scopedTree = tree.Where(item => matcher is null || matcher.Match(item.Path).HasMatches).ToArray();
        var historyRows = history.Files.Select(pair => new FileHistoryRow(pair.Key, pair.Value.Count, pair.Value.First, pair.Value.Last)).ToArray();
        var historyDocument = new
        {
            MostTouched = historyRows.OrderByDescending(row => row.Touches).ThenBy(row => row.Path, StringComparer.Ordinal).Take(top).ToArray(),
            LeastTouched = historyRows.Where(row => row.Touches > 1).OrderBy(row => row.Touches).ThenBy(row => row.Path, StringComparer.Ordinal).Take(top).ToArray(),
            Newest = historyRows.OrderByDescending(row => row.Last).ThenBy(row => row.Path, StringComparer.Ordinal).Take(top).ToArray(),
            Oldest = historyRows.OrderBy(row => row.First).ThenBy(row => row.Path, StringComparer.Ordinal).Take(top).ToArray(),
            Stale = historyRows.Where(row => row.Touches > 1).OrderBy(row => row.Last).ThenBy(row => row.Path, StringComparer.Ordinal).Take(top).ToArray(),
            CreatedOnce = historyRows.Where(row => row.Touches == 1).OrderBy(row => row.First).ThenBy(row => row.Path, StringComparer.Ordinal).ToArray()
        };
        var coChange = history.CoChange.Where(pair => pair.Value >= CoChangeMinimumCount)
            .Select(pair => new { Left = pair.Key.Left, Right = pair.Key.Right, Together = pair.Value })
            .OrderByDescending(pair => pair.Together).ThenBy(pair => pair.Left, StringComparer.Ordinal).ThenBy(pair => pair.Right, StringComparer.Ordinal)
            .Take(top).ToArray();
        var byType = scopedTree.GroupBy(item => Path.GetExtension(item.Path).TrimStart('.').ToLowerInvariant() is { Length: > 0 } extension ? extension : "(none)", StringComparer.Ordinal)
            .Select(group => new { Extension = group.Key, Count = group.Count() })
            .OrderByDescending(row => row.Count).ThenBy(row => row.Extension, StringComparer.Ordinal).ToArray();
        var large = scopedTree.Where(item => item.Size > LargeFileThresholdBytes).OrderByDescending(item => item.Size)
            .ThenBy(item => item.Path, StringComparer.Ordinal).ToArray();
        var illegal = GetIllegalNames(scopedTree);
        return ToJsonObject(new
        {
            History = historyDocument,
            CoChange = coChange,
            ByType = byType,
            Large = new { ThresholdBytes = LargeFileThresholdBytes, Count = large.Length, Files = large.Take(top).ToArray() },
            Illegal = illegal
        });
    }

    private sealed class GitCommandContext(IProcessRunner runner, CheckoutIdentity checkout, string runDirectory, Action<string>? progress)
    {
        private int _nextLog;
        public CheckoutIdentity Checkout { get; } = checkout;
        public string RepositoryRoot { get; } = checkout.RepositoryRoot;
        public string RunDirectory { get; } = runDirectory;
        public IProcessRunner ProcessRunner { get; } = runner;
        public List<string> LogPaths { get; } = [];
        public IEnumerable<string> RelativeLogPaths => LogPaths.Select(path => Path.GetRelativePath(RunDirectory, path));

        public Task<string> ReadTextAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
            => RunTextAsync(arguments, "git", cancellationToken);

        public async Task<string> RunTextAsync(IReadOnlyList<string> arguments, string executable, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _nextLog);
            var stdoutPath = Path.Combine(RunDirectory, $"child-{index:D3}.stdout.log");
            var stderrPath = Path.Combine(RunDirectory, $"child-{index:D3}.stderr.log");
            LogPaths.Add(stdoutPath);
            LogPaths.Add(stderrPath);
            var fullArguments = executable == "git" ? new[] { "-C", RepositoryRoot }.Concat(arguments).ToArray() : arguments.ToArray();
            var result = await ProcessRunner.RunAsync(new ProcessRequest
            {
                ExecutablePath = executable,
                Arguments = fullArguments,
                WorkingDirectory = RepositoryRoot,
                StandardOutputLogPath = stdoutPath,
                StandardErrorLogPath = stderrPath,
                ProgressInterval = TimeSpan.FromSeconds(15),
                Progress = progress is null ? null : update => progress(
                    $"Report child '{Path.GetFileName(executable)}' is still running after {update.Elapsed.ToString("c", CultureInfo.InvariantCulture)} " +
                    $"(stdout lines: {update.StandardOutputLineCount}; stderr lines: {update.StandardErrorLineCount}). Full output is retained in the run logs.")
            }, cancellationToken).ConfigureAwait(false);
            if (result.Outcome != OutcomeKind.Success || result.RawExitCode != 0)
            {
                var detail = result.Failure ?? string.Join(Environment.NewLine, result.StandardErrorTail);
                throw new InvalidOperationException($"{executable} {string.Join(' ', arguments)} failed with exit code {result.RawExitCode?.ToString(CultureInfo.InvariantCulture) ?? "unavailable"}. {detail}");
            }
            return await File.ReadAllTextAsync(stdoutPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
    }
}
