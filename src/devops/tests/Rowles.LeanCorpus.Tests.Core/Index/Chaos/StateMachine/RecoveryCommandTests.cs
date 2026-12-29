using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.StateMachine;
using Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;
using System.Text.RegularExpressions;
using FsCheck.Xunit;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Evidence;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Recovery;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

/// <summary>
/// Recovery as an explicit command language. Each command is plain text in the replay envelope,
/// so a failure is saved, shrunk and replayed through <c>CHAOS_REPLAY_FILE</c> without decoding bytes.
/// Every durable commit must survive a restart, a failed commit and a power loss in either mode.
/// </summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
[Technique(TestTechnique.PropertyBased)]
[Technique(TestTechnique.StateMachine)]
public sealed partial class RecoveryCommandTests
{
    private const string SavedReplay =
        "{\"Version\":1,\"Id\":{\"Format\":\"recovery\",\"Region\":\"commands\",\"Scenario\":\"partial-marker-then-power-loss\"}," +
        "\"Steps\":[],\"SegmentEnds\":[],\"Kind\":\"Recovery\",\"Commands\":[\"Add()\",\"Commit()\",\"Add()\"," +
        "\"Arm(PartialMarker, 3)\",\"Commit()\",\"Restart()\",\"Add()\",\"Arm(FailedRename, 0)\",\"Commit()\"," +
        "\"Add()\",\"Commit()\",\"PowerLoss(Aggressive)\",\"Corrupt()\",\"Add()\",\"Arm(PartialData, 2)\",\"Clear()\"," +
        "\"Commit()\",\"PowerLoss(Normal)\",\"Delete()\"]}";

    /// <summary>
    /// Replays one recovery case. Set CHAOS_REPLAY_FILE to an absolute path holding a saved
    /// <c>Chaos replay</c> attachment of kind Recovery; without it, the saved case above runs.
    /// </summary>
    [Fact]
    public void ReplayRecoveryCase()
    {
        var external = ChaosReplayFile.TryRead(ChaosReplayKind.Recovery);
        Assert.True(external is null || external.Commands.Length > 0, "The replay file holds no commands.");
        int fired = Run(external ?? ChaosReplayEnvelope.Parse(SavedReplay));
        // The saved case fails two commits: the partial marker and the failed rename.
        if (external is null)
            Assert.Equal(2, fired);
    }

    [Theory(DisplayName = "Recovery: Several damaged or missing commits in a row are passed over")]
    [InlineData("Add()", "Commit()", "Add()", "Commit()", "Corrupt()", "Corrupt()")]
    [InlineData("Add()", "Commit()", "Add()", "Commit()", "Corrupt()", "Delete()")]
    [InlineData("Add()", "Commit()", "Add()", "Commit()", "Delete()", "Corrupt()")]
    [InlineData("Add()", "Commit()", "Corrupt()", "Add()", "Commit()", "Corrupt()", "Add()", "Commit()", "Restart()")]
    public void DamagedCommitsInARowArePassedOver(params string[] commands)
        => Run(new ChaosReplayEnvelope(1, new("recovery", "commands", "damaged-in-a-row"), [], [])
        {
            Kind = ChaosReplayKind.Recovery,
            Commands = commands
        });

    // The list shrinks by removing commands, the inner arrays by simplifying each command.
    [Property(MaxTest = 12, EndSize = 10, Parallelism = 1)]
    public void GeneratedCommandsPreserveEveryDurableCommit(List<byte[]> encoded)
    {
        string[] commands = encoded.Take(12).Select(Decode).ToArray();
        ReplayEvidence.Check(new ChaosReplayEnvelope(1, new("recovery", "commands", "generated"), [], [])
        {
            Kind = ChaosReplayKind.Recovery,
            Commands = commands
        }, candidate => Run(candidate));
    }

    [Fact]
    public void MalformedCommandsAreRejected()
    {
        foreach (string command in new[] { "Add(1)", "Arm(Unknown, 1)", "Arm(PartialMarker, 999)", "PowerLoss(Soft)", "Drop()", "", " ", "Add", "add()", " Add()", "Add() ",
            "Add()\n", "Commit(2)", "Arm(PartialMarker)", "Arm(PartialMarker, 16)", "Arm(PartialMarker, -1)", "Arm(PartialMarker,3)", "Arm(99, 1)", "PowerLoss()", "PowerLoss(7)", "Add()Commit()" })
        {
            var replay = new ChaosReplayEnvelope(1, new("recovery", "commands", "malformed"), [], [])
            {
                Kind = ChaosReplayKind.Recovery,
                Commands = [command]
            };
            Assert.Throws<InvalidDataException>(() => Run(replay));
        }
    }

    internal static string Decode(byte[] command)
    {
        int Argument(int modulus) => command.Length > 1 ? command[1] % modulus : 0;
        return (command.Length == 0 ? 0 : command[0] % 8) switch
        {
            0 => "Add()",
            1 => "Commit()",
            2 => $"Arm({(RecoveryFaultKind)Argument(3)}, {(command.Length > 2 ? command[2] % 16 : 0)})",
            3 => "Restart()",
            4 => $"PowerLoss({(Argument(2) == 0 ? "Normal" : "Aggressive")})",
            5 => "Corrupt()",
            6 => "Delete()",
            _ => "Clear()"
        };
    }

    private static int Run(ChaosReplayEnvelope replay)
    {
        replay.Validate(new());
        if (replay.Id.Format != "recovery" || replay.Id.Region != "commands" || replay.Io is not null ||
            replay.Steps.Length != 0 || replay.SegmentEnds.Length != 0)
            throw new InvalidDataException("Expected a recovery command sequence.");
        var commands = (replay.Commands ?? throw new InvalidDataException("A recovery replay needs its command sequence."))
            .Select(Parse).ToArray();
        using var harness = new Harness();
        var model = IndexRecoveryModel.Empty;
        var trace = new List<string>();
        new ChaosEvidence().Replay(() => replay).Text("Recovery commands", () => string.Join(Environment.NewLine, trace)).Run(() =>
        {
            foreach (var command in commands)
            {
                trace.Add(command.Text);
                try
                {
                    model = harness.Apply(command, model);
                    harness.AssertCommitted(model.History.Latest.Documents);
                }
                catch (Exception error)
                {
                    error.Data["ChaosOperation"] = $"{command.Name}/{command.Mode}/{harness.LastFault}";
                    throw;
                }
            }
        });
        return harness.FiredFaults;
    }

    #region Commands

    [GeneratedRegex(@"^(?<name>Add|Commit|Clear|Restart|Corrupt|Delete)\(\)\z|^Arm\((?<fault>[A-Za-z]+), (?<prefix>\d{1,2})\)\z|^PowerLoss\((?<mode>[A-Za-z]+)\)\z",
        RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CommandPattern();

    private static RecoveryCommand Parse(string text)
    {
        var match = CommandPattern().Match(text);
        if (!match.Success)
            throw new InvalidDataException($"Unknown recovery command '{text}'.");
        if (match.Groups["name"].Success)
            return new(match.Groups["name"].Value, text);
        if (match.Groups["mode"].Success)
        {
            return Enum.TryParse(match.Groups["mode"].Value, out PowerLossMode mode) && Enum.IsDefined(mode)
                ? new("PowerLoss", text, Mode: mode)
                : throw new InvalidDataException($"Unknown power-loss mode in '{text}'.");
        }
        int prefix = int.Parse(match.Groups["prefix"].Value, System.Globalization.CultureInfo.InvariantCulture);
        return Enum.TryParse(match.Groups["fault"].Value, out RecoveryFaultKind fault) && Enum.IsDefined(fault) && prefix < 16
            ? new("Arm", text, fault, prefix)
            : throw new InvalidDataException($"Unknown fault in '{text}'.");
    }

    #endregion

    #region Harness

    private sealed class Harness : IDisposable
    {
        private const string DamagedCommit = "{corrupt commit";
        private readonly StateMachineTestDirectory _directory = new();
        private readonly string _root;
        private DurabilityOracle _oracle = null!;
        private StorageFaultPlan? _plan;
        private MMapDirectory? _writerDirectory;
        private IndexWriter? _writer;
        private RecoveryCommand? _armed;

        internal RecoveryFaultKind? LastFault { get; private set; }
        internal int FiredFaults { get; private set; }

        internal Harness()
        {
            _root = _directory.CreateChildPath("index");
            Open();
            Writer.Commit();
        }

        private IndexWriter Writer => _writer ?? throw new ObjectDisposedException(nameof(Harness));

        internal IndexRecoveryModel Apply(RecoveryCommand command, IndexRecoveryModel model)
        {
            switch (command.Name)
            {
                case "Add":
                    var document = ModelDocument.Create(model.NextId);
                    Writer.AddDocument(document.ToLeanDocument());
                    return model.Add(document);
                case "Commit":
                    return Commit(model);
                case "Arm":
                    _armed = command;
                    return model;
                case "Clear":
                    _armed = null;
                    return model;
                case "Restart":
                    Close();
                    Open();
                    return model.Reopen();
                case "PowerLoss":
                    // Durable commits returned before the power loss must survive in either mode.
                    Close();
                    _oracle.PowerLoss(command.Mode);
                    Open();
                    return model.Reopen();
                case "Corrupt" or "Delete":
                    return Damage(command.Name == "Corrupt", model);
                default:
                    throw new InvalidDataException($"Unknown recovery command '{command.Text}'.");
            }
        }

        private IndexRecoveryModel Commit(IndexRecoveryModel model)
        {
            if (_armed is not { } armed)
            {
                Writer.Commit();
                return model.Commit();
            }

            LastFault = armed.Fault;
            int next = Writer.CurrentCommitGeneration + 1;
            var rule = armed.Fault switch
            {
                RecoveryFaultKind.PartialMarker => new StorageRule(FileOperation.Write, StorageEffect.PartialWrite, ".tmp",
                    Bytes: armed.Prefix, After: StoreCheckpoint.DataFilesPersisted),
                RecoveryFaultKind.FailedRename => new StorageRule(FileOperation.Move, StorageEffect.Fail, $"segments_{next}"),
                _ => new StorageRule(FileOperation.Write, StorageEffect.PartialWrite, ".pos", Bytes: armed.Prefix)
            };
            _armed = null;
            Exception? failure = null;
            int hits;
            Swap(rule);
            using (var observer = Writer.RegisterCheckpointObserver(_plan!.Reach))
            {
                try { Writer.Commit(); }
                catch (IOException error) { failure = error; }
                Assert.Null(observer.Failure);
                hits = _plan.HitCount(0);
            }
            Swap(null);
            if (failure is null)
            {
                // Nothing to flush means no data write to fault; the commit then succeeds normally.
                Assert.Equal(0, hits);
                return model.Commit();
            }
            Assert.True(hits > 0, "The commit failed without its armed fault.");
            FiredFaults++;
            Close();
            Open();
            return model.Reopen();
        }

        private IndexRecoveryModel Damage(bool corrupt, IndexRecoveryModel model)
        {
            // The baseline commit cannot be removed, so damage needs an older generation to fall back to.
            if (model.History.Commits.Count < 2)
                return model;
            Close();
            var latest = IndexRecovery.RecoverLatestCommit(_root, cleanupOrphans: false)
                ?? throw new InvalidDataException("The command index unexpectedly has no commit.");
            if (corrupt)
                File.WriteAllText(latest.CommitFilePath, DamagedCommit);
            else
                File.Delete(latest.CommitFilePath);
            // Commits damaged earlier stay on disk, and recovery reports each one it passes, newest first.
            int[] damaged = Directory.GetFiles(_root, "segments_*").Where(static path => Path.GetExtension(path).Length == 0)
                .OrderByDescending(Generation).TakeWhile(static path => File.ReadAllText(path) == DamagedCommit).Select(Generation).ToArray();
            Assert.Equal(corrupt, damaged.Contains(latest.Generation));
            var record = RecoveryProbe.Recover(_root, path => IndexRecovery.RecoverLatestCommit(path, cleanupOrphans: true));
            Assert.Equal("selected", record.Outcome);
            Assert.Equal(damaged, record.Rejections.Select(static rejection => rejection.Generation));
            Assert.All(record.Rejections, static rejection => Assert.Equal("invalid_data", rejection.Reason));
            Open();
            return model.Fallback(invalidLatestCommitPresent: corrupt);

            static int Generation(string path) => int.Parse(Path.GetFileName(path)["segments_".Length..], System.Globalization.CultureInfo.InvariantCulture);
        }

        internal void AssertCommitted(IReadOnlyDictionary<string, ModelDocument> expected)
        {
            using var directory = new MMapDirectory(_root);
            using var searcher = new IndexSearcher(directory);
            var results = searcher.Search(new MatchAllDocsQuery(), Math.Max(1, expected.Count + 1), CancellationToken.None);
            Assert.Equal(expected.Count, results.TotalHits);
            var actual = results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0])
                .Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual);
        }

        // Whatever is on disk while no writer is open is the durable state the next oracle starts from.
        private void Open()
        {
            _oracle = new DurabilityOracle(_root);
            _oracle.CaptureBaseline();
            Swap(null);
            _writerDirectory = new MMapDirectory(_root);
            _writer = new IndexWriter(_writerDirectory, new IndexWriterConfig
            {
                MaxBufferedDocs = 3,
                DurableCommits = true,
                DeletionPolicy = new KeepLastNCommitsPolicy(64),
                MergePolicy = NoMergePolicy.Instance
            });
        }

        private void Swap(StorageRule? rule)
        {
            if (_plan is { } previous)
            {
                Assert.Null(previous.ObservationFailure);
                previous.Dispose();
            }
            _plan = rule is null
                ? new StorageFaultPlan(_root, byteBudget: null, durability: _oracle)
                : new StorageFaultPlan(_root, byteBudget: null, durability: _oracle, rule);
        }

        private void Close()
        {
            _writer?.Dispose();
            _writer = null;
            _writerDirectory?.Dispose();
            _writerDirectory = null;
        }

        public void Dispose()
        {
            Close();
            _plan?.Dispose();
            _directory.Dispose();
        }
    }

    #endregion
}
