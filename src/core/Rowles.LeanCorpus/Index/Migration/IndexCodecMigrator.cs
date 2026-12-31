using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Codecs.CodecKit;
using System.Diagnostics;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Migration;

/// <summary>
/// Plans and executes LeanCorpus codec migrations.
/// </summary>
public static partial class IndexCodecMigrator
{
    private delegate void BuiltInMigrationWriter(MigrationRewriteContext context);

    // This is intentionally keyed by stable catalogue identifiers, never by physical
    // extensions. The catalogue remains the sole authority for file recognition and
    // migration behaviour; this table connects established normal writers to their
    // logical persistent role until each writer supplies a descriptor handler directly.
    private static readonly IReadOnlyDictionary<string, BuiltInMigrationWriter> BuiltInMigrationWriters =
        new Dictionary<string, BuiltInMigrationWriter>(StringComparer.Ordinal)
        {
            ["leancorpus.vectors.float32"] = static context => RewriteVectorPresence(context),
            ["leancorpus.vectors.quantised"] = static context => RewriteQuantisedVector(context),
            ["leancorpus.term-dictionary.data"] = static context => RewriteTermDictionary(context.SourcePath, context.TargetPath),
            ["leancorpus.postings.data"] = static context => RewritePostings(context.TargetDirectory, context.Action, context.SegmentIdMap, context.Catalog),
            ["leancorpus.norms.data"] = static context => RewriteNorms(context.SourcePath, context.TargetPath),
            ["leancorpus.field-lengths.data"] = static context => RewriteFieldLengths(context.SourcePath, context.TargetPath, ExpectedSegmentDocumentCount(context) ?? throw new InvalidDataException("Field-length migration requires owning segment metadata.")),
            ["leancorpus.doc-values.numeric"] = static context => RewriteNumericDocValues(context.SourcePath, context.TargetPath, ExpectedSegmentDocumentCount(context)),
            ["leancorpus.doc-values.sorted"] = static context => RewriteSortedDocValues(context.SourcePath, context.TargetPath, ExpectedSegmentDocumentCount(context)),
            ["leancorpus.doc-values.sorted-set"] = static context => RewriteSortedSetDocValues(context.SourcePath, context.TargetPath, ExpectedSegmentDocumentCount(context)),
            ["leancorpus.doc-values.sorted-numeric"] = static context => RewriteSortedNumericDocValues(context.SourcePath, context.TargetPath, ExpectedSegmentDocumentCount(context)),
            ["leancorpus.doc-values.binary"] = static context => RewriteBinaryDocValues(context.SourcePath, context.TargetPath, ExpectedSegmentDocumentCount(context)),
            ["leancorpus.doc-values.int64"] = static context => RewriteInt64DocValues(context.SourcePath, context.TargetPath, ExpectedSegmentDocumentCount(context)),
            ["leancorpus.doc-values.int64-sorted-numeric"] = static context => RewriteInt64SortedNumericDocValues(context.SourcePath, context.TargetPath, ExpectedSegmentDocumentCount(context)),
            ["leancorpus.numeric-structures.bkd"] = static context => RewriteBkd(context.SourcePath, context.TargetPath),
            ["leancorpus.numeric-structures.int64-bkd"] = static context => RewriteInt64Bkd(context.SourcePath, context.TargetPath),
            ["leancorpus.numeric-structures.numeric-index"] = static context => RewriteNumericIndex(context.SourcePath, context.TargetPath),
            ["leancorpus.numeric-structures.int64-numeric-index"] = static context => RewriteInt64NumericIndex(context.SourcePath, context.TargetPath),
            ["leancorpus.deletes.parent-bitset"] = static context => RewriteParentBitSet(context.SourcePath, context.TargetPath),
            ["leancorpus.deletes.live-docs"] = static context => RewriteLiveDocs(context),
            ["leancorpus.stored-fields.data"] = static context => RewriteStoredFields(
                context.TargetDirectory, context.Action, context.SegmentIdMap, context.Catalog),
            ["leancorpus.stored-fields.index"] = static context => RewriteStoredFields(
                context.TargetDirectory, context.Action, context.SegmentIdMap, context.Catalog),
            ["leancorpus.term-vectors.data"] = static context => RewriteTermVectors(context.TargetDirectory, context.Action, context.SegmentIdMap),
            ["leancorpus.term-vectors.index"] = static context => RewriteTermVectors(context.TargetDirectory, context.Action, context.SegmentIdMap),
        };

    /// <summary>
    /// Runs a codec migration or returns the dry-run plan when <see cref="IndexCodecMigrationOptions.DryRun"/> is <c>true</c>.
    /// </summary>
    /// <param name="directory">The index directory.</param>
    /// <param name="options">Migration options.</param>
    /// <returns>The migration result.</returns>
    public static IndexCodecMigrationResult Migrate(MMapDirectory directory, IndexCodecMigrationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        PlatformFileSystem.ThrowIfBrowser("Index codec migration");
        options ??= new IndexCodecMigrationOptions();

        var sw = Stopwatch.StartNew();
        using var activity = LeanCorpusActivitySource.Source.StartActivity(LeanCorpusActivitySource.CodecMigrationMigrate);
        IndexCodecMigrationResult? result = null;
        var usesStaging = false;
        try
        {
            string lockPath = Path.Combine(directory.DirectoryPath, "write.lock");
            var migrationLock = FileOpenRetry.OpenWriteLock(lockPath);
            try
            {
                result = MigrateCore(directory, options, out usesStaging);
            }
            finally
            {
                FileOpenRetry.ReleaseWriteLock(migrationLock, lockPath);
            }
            return result;
        }
        finally
        {
            sw.Stop();
            var succeeded = result?.Succeeded ?? false;
            activity?.SetTag("operation.succeeded", succeeded);
            activity?.SetTag("index.migration.dry_run", options.DryRun);
            activity?.SetTag("index.migration.action_count", result?.ExecutedActions.Count ?? 0);
            activity?.SetTag("index.migration.executed_action_count", result?.DryRun == true ? 0 : result?.ExecutedActions.Count ?? 0);
            activity?.SetTag("index.migration.succeeded", succeeded);
            activity?.SetTag("index.migration.uses_staging", usesStaging);
            activity?.SetTag("index.issue_count", result?.Issues.Count ?? 0);

            LeanCorpusMaintenanceMetrics.RecordCodecMigrationMigrate(sw.Elapsed, succeeded, options.DryRun, usesStaging);
        }
    }

    /// <summary>Whether something in the index could not be read. A folder without any index has nothing to read.</summary>
    private static bool HasUnreadableFiles(IndexCodecMigrationPlan plan)
        => plan.Issues.Any(issue => issue.Severity == IndexCheckSeverity.Error &&
            (issue.Code != IndexCheckIssueCodes.NoCommitFile || plan.Inventory.OrphanFiles.Count > 0));

    private static IndexCodecMigrationResult MigrateCore(
        MMapDirectory directory,
        IndexCodecMigrationOptions options,
        out bool usesStaging)
    {
        usesStaging = true;
        var plan = PlanCore(directory, options);

        if (options.DryRun)
        {
            return new IndexCodecMigrationResult
            {
                Succeeded = plan.CanExecute,
                DryRun = true,
                SourceDirectory = directory.DirectoryPath,
                StagingDirectory = options.StagingDirectory,
                ExecutedActions = plan.Actions,
                ValidationResult = null,
                Issues = plan.Issues
            };
        }

        if (!plan.CanExecute)
            return new IndexCodecMigrationResult
            {
                Succeeded = false, DryRun = false, SourceDirectory = directory.DirectoryPath,
                StagingDirectory = options.StagingDirectory, ExecutedActions = [], ValidationResult = null,
                Issues = plan.Issues.Concat(plan.Actions.Where(static action => !action.CanExecute).Select(action => new IndexCheckIssue
                {
                    Severity = IndexCheckSeverity.Error, Code = IndexCheckIssueCodes.UnsupportedMigrationPath,
                    Message = action.ReasonCannotExecute ?? $"Migration of '{action.SourcePath}' is unsupported.",
                    FileName = action.FileName, SegmentId = action.SegmentId, IsRepairable = false
                })).ToArray()
            };

        var resumableStagingDirectory = TryRecoverInterruptedMigration(
            directory.DirectoryPath,
            plan,
            options.Catalog,
            out var recoveredPublication);

        if (recoveredPublication || plan.Actions.Count == 0)
        {
            return new IndexCodecMigrationResult
            {
                // A file that cannot be read has no action either, so an empty plan is not always a finished one.
                Succeeded = recoveredPublication || !options.ValidateBeforeMigration || !HasUnreadableFiles(plan),
                DryRun = false,
                SourceDirectory = directory.DirectoryPath,
                StagingDirectory = options.StagingDirectory,
                ExecutedActions = [],
                ValidationResult = null,
                Issues = plan.Issues
            };
        }

        if (options.ValidateBeforeMigration)
        {
            var validation = IndexValidator.Check(directory, new IndexCheckOptions { Deep = true, Catalog = options.Catalog });
            var ignoredSegments = new HashSet<string>(
                plan.Actions
                    .Where(static action => action.SourcePath.EndsWith(".dic", StringComparison.Ordinal))
                    .Select(static action => action.SegmentId ?? string.Empty),
                StringComparer.Ordinal);
            if (HasErrors(validation, ignoredSegments))
            {
                return new IndexCodecMigrationResult
                {
                    Succeeded = false,
                    DryRun = false,
                    SourceDirectory = directory.DirectoryPath,
                    StagingDirectory = options.StagingDirectory,
                    ExecutedActions = [],
                    ValidationResult = validation,
                    Issues = validation.DetailedIssues
                };
            }
        }

        var sourceDirectory = directory.DirectoryPath;

        if (plan.Inventory.CommitGeneration is not int sourceCommitGeneration)
        {
            var issues = new List<IndexCheckIssue>(plan.Issues)
            {
                new()
                {
                    Severity = IndexCheckSeverity.Error,
                    Code = IndexCheckIssueCodes.NoCommitFile,
                    Message = "Cannot perform an atomic codec migration: no readable commit file exists.",
                    IsRepairable = false,
                    SuggestedActions = IndexRepairRecommendations.ForIssue(IndexCheckIssueCodes.NoCommitFile)
                }
            };

            return new IndexCodecMigrationResult
            {
                Succeeded = false,
                DryRun = false,
                SourceDirectory = sourceDirectory,
                StagingDirectory = options.StagingDirectory,
                ExecutedActions = [],
                ValidationResult = null,
                Issues = issues
            };
        }

        var targetDirectory = resumableStagingDirectory ??
            ResolveStagingDirectory(sourceDirectory, options.StagingDirectory);
        // Refused before anything is recorded: a marker naming this directory would block the index.
        if (resumableStagingDirectory is null && FileOpenRetry.DirectoryExists(targetDirectory))
        {
            return new IndexCodecMigrationResult
            {
                Succeeded = false,
                DryRun = false,
                SourceDirectory = sourceDirectory,
                StagingDirectory = targetDirectory,
                ExecutedActions = [],
                ValidationResult = null,
                Issues =
                [
                    .. plan.Issues,
                    new IndexCheckIssue
                    {
                        Severity = IndexCheckSeverity.Error,
                        Code = IndexCheckIssueCodes.UnsupportedMigrationPath,
                        Message = $"Staging directory '{targetDirectory}' already exists. Remove it or choose another; nothing was changed.",
                        IsRepairable = true,
                        SuggestedActions = IndexRepairRecommendations.ForIssue(IndexCheckIssueCodes.UnsupportedMigrationPath)
                    }
                ]
            };
        }

        var segmentIdMap = BuildSegmentIdMap(plan.Actions, sourceCommitGeneration);
        var now = DateTimeOffset.UtcNow;
        var marker = new IndexMigrationMarker
        {
            State = IndexMigrationState.Prepared,
            SourceDirectory = sourceDirectory,
            StagingDirectory = targetDirectory,
            StagingOwner = Guid.NewGuid().ToString("N"),
            SourceCommitGeneration = sourceCommitGeneration,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            PlannedActions = plan.Actions
        };
        var newCommitGeneration = sourceCommitGeneration + 1;

        var executed = new List<IndexCodecMigrationAction>();
        var currentState = marker.State;
        try
        {
            // Claimed before the new marker replaces the old one, so there is no moment when the directory has no owner.
            if (resumableStagingDirectory is not null)
                MigrationStaging.Claim(targetDirectory, marker.StagingOwner);
            IndexMigrationRecovery.WriteMarker(sourceDirectory, marker, durable: true);
            if (resumableStagingDirectory is null)
                PrepareStagingDirectory(sourceDirectory, targetDirectory, marker.StagingOwner);
            IndexMigrationRecovery.WriteMarker(
                sourceDirectory,
                marker with { State = IndexMigrationState.InProgress, UpdatedAtUtc = DateTimeOffset.UtcNow },
                durable: true);
            currentState = IndexMigrationState.InProgress;

            if (resumableStagingDirectory is null)
            {
                var inferredUsages = InferSegmentFieldUsages(directory, segmentIdMap.Keys, options.Catalog);
                RewriteStagedSegments(targetDirectory, plan.Actions, options, segmentIdMap, executed, inferredUsages);
                WriteMigratedCommit(targetDirectory, plan, segmentIdMap, newCommitGeneration, inferredUsages);
                CopyMigratedStats(sourceDirectory, targetDirectory, sourceCommitGeneration, newCommitGeneration);
            }
            else
            {
                // Recovery verified this staged generation and every file it references.
                executed.AddRange(plan.Actions);
            }

            IndexCheckResult? validationResult = null;
            if (options.ValidateAfterMigration)
            {
                using var target = new MMapDirectory(targetDirectory);
                validationResult = IndexValidator.Check(target, new IndexCheckOptions { Deep = true, Catalog = options.Catalog });
                if (HasErrors(validationResult))
                {
                    IndexMigrationRecovery.WriteMarker(
                        sourceDirectory,
                        marker with { State = IndexMigrationState.Failed, UpdatedAtUtc = DateTimeOffset.UtcNow },
                        durable: true);
                    return new IndexCodecMigrationResult
                    {
                        Succeeded = false,
                        DryRun = false,
                        SourceDirectory = sourceDirectory,
                        StagingDirectory = targetDirectory,
                        ExecutedActions = executed,
                        ValidationResult = validationResult,
                        Issues = validationResult.DetailedIssues
                    };
                }
            }

            using (var target = new MMapDirectory(targetDirectory))
            {
                string candidateCommitPath = Path.Combine(targetDirectory, $"segments_{newCommitGeneration}");
                var candidateCheck = new IndexCheckResult();
                var candidateCommit = IndexFileInspector.TryReadCommit(
                    candidateCommitPath, newCommitGeneration, candidateCheck)
                    ?? throw new InvalidDataException(
                        "Migration candidate commit did not validate at the intended generation: " +
                        string.Join("; ", candidateCheck.DetailedIssues.Select(static issue => issue.Message)));
                var candidateSegments = new List<SegmentInfo>(candidateCommit.Segments.Count);
                for (int index = 0; index < candidateCommit.Segments.Count; index++)
                {
                    string segmentId = candidateCommit.Segments[index];
                    var segment = SegmentInfo.ReadFrom(Path.Combine(targetDirectory, segmentId + ".seg"));
                    if (!string.Equals(segment.SegmentId, segmentId, StringComparison.Ordinal))
                        throw new InvalidDataException(
                            $"Migration candidate segment metadata names '{segment.SegmentId}', expected '{segmentId}'.");
                    candidateCommit.GetSegmentState(index)?.ApplyTo(segment);
                    candidateSegments.Add(segment);
                }
                VectorMutationGuard.EnsureCanRewrite(target, candidateSegments);
            }
            string sourceCommitPath = Path.Combine(sourceDirectory, $"segments_{sourceCommitGeneration}");
            var sourceCommitCheck = new IndexCheckResult();
            var current = IndexFileInspector.TryReadCommit(sourceCommitPath, sourceCommitGeneration, sourceCommitCheck);
            if (current is null)
                throw new InvalidOperationException("The source commit changed before migration publication.");
            PublishStagingFiles(sourceDirectory, targetDirectory, newCommitGeneration);

            IndexMigrationRecovery.WriteMarker(
                sourceDirectory,
                marker with { State = IndexMigrationState.Published, UpdatedAtUtc = DateTimeOffset.UtcNow },
                durable: true);
            currentState = IndexMigrationState.Published;

            var resultIssues = new List<IndexCheckIssue>(plan.Issues);
            try
            {
                CleanupMigratedSourceFiles(sourceDirectory, options.Catalog);
            }
            catch (Exception ex) when (IsMigrationFailure(ex))
            {
                resultIssues.Add(new IndexCheckIssue
                {
                    Severity = IndexCheckSeverity.Warning,
                    Code = IndexCheckIssueCodes.MigrationStagingCleanupFailed,
                    Message = $"Migration was published, but post-publication cleanup could not be completed: {ex.Message}",
                    IsRepairable = true,
                    SuggestedActions = IndexRepairRecommendations.ForIssue(IndexCheckIssueCodes.MigrationStagingCleanupFailed)
                });
            }

            if (TryDeleteStagingDirectory(targetDirectory, out var cleanupIssue))
                resultIssues.Add(cleanupIssue);

            return new IndexCodecMigrationResult
            {
                Succeeded = true,
                DryRun = false,
                SourceDirectory = sourceDirectory,
                StagingDirectory = targetDirectory,
                ExecutedActions = executed,
                ValidationResult = validationResult,
                Issues = resultIssues
            };
        }
        catch (Exception ex) when (IsMigrationFailure(ex))
        {
            if (currentState is not IndexMigrationState.Published)
            {
                IndexMigrationRecovery.WriteMarker(
                    sourceDirectory,
                    marker with { State = IndexMigrationState.Failed, UpdatedAtUtc = DateTimeOffset.UtcNow },
                    durable: true);
            }

            var issues = new List<IndexCheckIssue>(plan.Issues)
            {
                new()
                {
                    Severity = IndexCheckSeverity.Error,
                    Code = IndexCheckIssueCodes.UnsupportedMigrationPath,
                    Message = ex.Message,
                    IsRepairable = true,
                    SuggestedActions = IndexRepairRecommendations.ForIssue(IndexCheckIssueCodes.UnsupportedMigrationPath)
                }
            };

            return new IndexCodecMigrationResult
            {
                Succeeded = false,
                DryRun = false,
                SourceDirectory = sourceDirectory,
                StagingDirectory = targetDirectory,
                ExecutedActions = executed,
                ValidationResult = null,
                Issues = issues
            };
        }
    }

    private static void RewriteStagedSegments(
        string targetDirectory,
        IReadOnlyList<IndexCodecMigrationAction> actions,
        IndexCodecMigrationOptions options,
        Dictionary<string, string> segmentIdMap,
        List<IndexCodecMigrationAction> executed,
        IReadOnlyDictionary<string, Dictionary<string, FieldUsage>> inferredUsages)
    {
        CleanupTemporaryFiles(targetDirectory, options.Catalog);
        MaterialiseCompoundMembers(targetDirectory, actions);

        var rewrittenTargetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rewrittenCoordinatedFamilies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var action in actions)
        {
            ExecuteRewrite(
                targetDirectory,
                action,
                options.Catalog,
                rewrittenCoordinatedFamilies,
                segmentIdMap,
                rewrittenTargetPaths);
            executed.Add(action);
        }

        HashSet<string> segmentsWithoutVersions = FindSegmentsWithoutVersions(targetDirectory, segmentIdMap);
        MigrateSegmentSidecars(targetDirectory, segmentIdMap, rewrittenTargetPaths, options.Catalog, inferredUsages);
        RepackMigratedCompoundSegments(targetDirectory, actions, segmentIdMap, options.Catalog);
        foreach (string segmentId in segmentIdMap.Values)
        {
            var segment = SegmentInfo.ReadFrom(Path.Combine(targetDirectory, segmentId + ".seg"));
            if (segmentsWithoutVersions.Contains(segmentId) && !IsOrderedAsSearched(targetDirectory, segment, options.Catalog))
                segment = segment.DeepCopy(keepIndexSort: false);
            Indexer.SegmentFlusher.RefreshSegmentSize(segment, targetDirectory, options.Catalog);
        }
    }

    private static string? TryRecoverInterruptedMigration(
        string sourceDirectory,
        IndexCodecMigrationPlan plan,
        CodecCatalog catalog,
        out bool recoveredPublication)
    {
        recoveredPublication = false;
        var marker = IndexMigrationRecovery.GetState(sourceDirectory);
        if (marker.State is IndexMigrationState.None)
            return null;

        if (!PathsEqual(marker.SourceDirectory, sourceDirectory))
        {
            throw new InvalidDataException(
                $"Migration recovery marker belongs to '{marker.SourceDirectory}', not '{sourceDirectory}'. Staging data has been preserved.");
        }

        if (marker.SourceCommitGeneration is int sourceGen)
        {
            var expectedGeneration = sourceGen + 1;
            var published = IndexRecovery.RecoverLatestCommit(
                sourceDirectory,
                cleanupOrphans: false,
                catalog);
            if (published?.Generation == expectedGeneration)
            {
                var publishedCommitPath = Path.Combine(sourceDirectory, $"segments_{expectedGeneration}");
                if (!string.IsNullOrWhiteSpace(marker.StagingDirectory) &&
                    FileOpenRetry.DirectoryExists(marker.StagingDirectory) &&
                    !PathsEqual(marker.StagingDirectory, sourceDirectory))
                {
                    var stagedCommitPath = Path.Combine(marker.StagingDirectory, $"segments_{expectedGeneration}");
                    if (FileOpenRetry.FileExists(stagedCommitPath) &&
                        !FilesEqual(publishedCommitPath, stagedCommitPath))
                    {
                        throw new InvalidDataException(
                            $"Migration recovery found a valid generation {expectedGeneration} commit that differs from staged publication data. The previous commit and staging data have been preserved.");
                    }
                }

                // The commit rename may have succeeded even when the directory
                // barrier failed. Re-establish all referenced file and directory
                // barriers, then validate before discarding the staged recovery copy.
                CompletePublishedMigration(sourceDirectory, expectedGeneration, catalog);
                if (marker.State is not IndexMigrationState.Published)
                {
                    IndexMigrationRecovery.WriteMarker(
                        sourceDirectory,
                        marker with { State = IndexMigrationState.Published, UpdatedAtUtc = DateTimeOffset.UtcNow },
                        durable: true);
                }

                TryRemoveStaging(marker);

                // The marker stays after a finished migration, so files that are old now need a new one.
                recoveredPublication = plan.Actions.Count == 0;
                return null;
            }

            if (plan.Inventory.CommitGeneration == sourceGen &&
                PathsEqual(marker.SourceDirectory, sourceDirectory) &&
                MigrationActionsMatch(marker.PlannedActions, plan.Actions) &&
                !string.IsNullOrWhiteSpace(marker.StagingDirectory) &&
                FileOpenRetry.DirectoryExists(marker.StagingDirectory) &&
                !PathsEqual(marker.StagingDirectory, sourceDirectory) &&
                // Publishing deletes the directory with everything in it.
                MigrationStaging.IsOwned(marker) &&
                IsReusableStagingDirectory(
                    sourceDirectory,
                    marker.StagingDirectory,
                    sourceGen,
                    catalog))
            {
                return marker.StagingDirectory;
            }

            // Once published, the intended commit is an ordinary one that a deletion policy may keep behind newer ones.
            var intendedCommitPath = Path.Combine(sourceDirectory, $"segments_{expectedGeneration}");
            if (marker.State is not IndexMigrationState.Published &&
                (FileOpenRetry.FileExists(intendedCommitPath) || FileOpenRetry.DirectoryExists(intendedCommitPath)))
            {
                throw new InvalidDataException(
                    $"Migration cannot resume because '{intendedCommitPath}' exists but is not the validated published migration commit. The previous commit and staging data have been preserved.");
            }
        }

        TryRemoveStaging(marker);
        IndexMigrationRecovery.Abandon(sourceDirectory);
        return null;
    }

    private static void CompletePublishedMigration(
        string sourceDirectory,
        int generation,
        CodecCatalog catalog)
    {
        var recovery = IndexRecovery.RecoverLatestCommit(
            sourceDirectory,
            cleanupOrphans: false,
            catalog);
        if (recovery?.Generation != generation)
        {
            throw new InvalidDataException(
                $"Migration commit generation {generation} is not the latest valid commit in '{sourceDirectory}'. Staging data has been preserved.");
        }

        var segmentIds = new HashSet<string>(recovery.SegmentIds, StringComparer.Ordinal);
        foreach (var file in FileOpenRetry.EnumerateFiles(sourceDirectory, "*"))
        {
            var fileName = Path.GetFileName(file);
            if (SegmentFileSet.IsOwnedByAnySegment(fileName, segmentIds) &&
                !SegmentFileSet.IsTemporaryFileName(fileName, catalog))
            {
                DirectoryFsync.SyncFile(file, strict: true);
            }
        }

        var statsPath = Path.Combine(sourceDirectory, $"stats_{generation}.json");
        if (FileOpenRetry.FileExists(statsPath))
            DirectoryFsync.SyncFile(statsPath, strict: true);

        var commitPath = Path.Combine(sourceDirectory, $"segments_{generation}");
        DirectoryFsync.SyncFile(commitPath, strict: true);
        DirectoryFsync.Sync(sourceDirectory, strict: true);
        DirtyFileTracker.Forget(commitPath);
        DirtyFileTracker.MarkDurableGeneration(sourceDirectory, generation);

        using var directory = new MMapDirectory(sourceDirectory);
        var validation = IndexValidator.Check(
            directory,
            new IndexCheckOptions { Deep = true, Catalog = catalog });
        if (validation.DetailedIssues.Any(static issue =>
                issue.Severity == IndexCheckSeverity.Error &&
                issue.Code != IndexCheckIssueCodes.MigrationInProgress))
        {
            throw new InvalidDataException(
                $"Published migration commit generation {generation} failed deep validation. Staging data has been preserved.");
        }
    }

    private static bool IsReusableStagingDirectory(
        string sourceDirectory,
        string stagingDirectory,
        int sourceCommitGeneration,
        CodecCatalog catalog)
    {
        try
        {
            var sourceCommitPath = Path.Combine(sourceDirectory, $"segments_{sourceCommitGeneration}");
            var stagedSourceCommitPath = Path.Combine(stagingDirectory, $"segments_{sourceCommitGeneration}");
            if (!FileOpenRetry.FileExists(sourceCommitPath) ||
                !FileOpenRetry.FileExists(stagedSourceCommitPath) ||
                !FilesEqual(sourceCommitPath, stagedSourceCommitPath))
            {
                return false;
            }

            var recovery = IndexRecovery.RecoverLatestCommit(
                stagingDirectory,
                cleanupOrphans: false,
                catalog);
            if (recovery?.Generation != sourceCommitGeneration + 1)
                return false;

            using var directory = new MMapDirectory(stagingDirectory);
            var validation = IndexValidator.Check(
                directory,
                new IndexCheckOptions { Deep = true, Catalog = catalog });
            return !HasErrors(validation);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or FileNotFoundException)
        {
            return false;
        }
    }

    private static bool MigrationActionsMatch(
        IReadOnlyList<IndexCodecMigrationAction> previous,
        IReadOnlyList<IndexCodecMigrationAction> current)
    {
        if (previous.Count != current.Count)
            return false;

        var pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        for (var i = 0; i < previous.Count; i++)
        {
            var left = previous[i];
            var right = current[i];
            if (left.Kind != right.Kind ||
                !pathComparer.Equals(left.SourcePath, right.SourcePath) ||
                !pathComparer.Equals(left.TargetPath, right.TargetPath) ||
                !left.SourcePaths.SequenceEqual(right.SourcePaths, pathComparer) ||
                !string.Equals(left.SegmentId, right.SegmentId, StringComparison.Ordinal) ||
                !string.Equals(left.FileName, right.FileName, StringComparison.Ordinal) ||
                !string.Equals(left.FormatId, right.FormatId, StringComparison.Ordinal) ||
                !string.Equals(left.FamilyId, right.FamilyId, StringComparison.Ordinal) ||
                !string.Equals(left.CompoundFileName, right.CompoundFileName, StringComparison.Ordinal) ||
                left.FromVersion != right.FromVersion ||
                left.ToVersion != right.ToVersion ||
                left.CanExecute != right.CanExecute ||
                !string.Equals(left.ReasonCannotExecute, right.ReasonCannotExecute, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsMigrationFailure(Exception ex)
        => ex is not OutOfMemoryException and not AccessViolationException;

    private static bool HasErrors(IndexCheckResult result)
        => result.DetailedIssues.Any(static issue => issue.Severity == IndexCheckSeverity.Error);

    private static bool HasErrors(IndexCheckResult result, HashSet<string> segmentsAwaitingTermDictionaryMigration)
        => result.DetailedIssues.Any(issue =>
            issue.Severity == IndexCheckSeverity.Error &&
            // The marker belongs to the interrupted migration being resumed.
            issue.Code != IndexCheckIssueCodes.MigrationInProgress &&
            !(IsLegacyTermDictionaryReadFailure(issue) && segmentsAwaitingTermDictionaryMigration.Contains(issue.SegmentId ?? string.Empty)));

    private static bool IsLegacyTermDictionaryReadFailure(IndexCheckIssue issue)
        => (issue.Code == IndexCheckIssueCodes.PostingsReadFailure || issue.Code == IndexCheckIssueCodes.StoredFieldsReadFailure)
           && issue.Message is not null
           && issue.Message.Contains("term dictionary format", StringComparison.OrdinalIgnoreCase);
}
