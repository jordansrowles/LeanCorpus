using Rowles.LeanCorpus.Codecs.CodecKit;
using System.IO;
using System.Diagnostics;
using System.Buffers.Binary;
using Rowles.LeanCorpus.Codecs;
using Rowles.LeanCorpus.Codecs.DocValues;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Codecs.TermVectors;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Codecs.TermDictionary;
using Rowles.LeanCorpus.Index.Format;
using Rowles.LeanCorpus.Index.Compatibility;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;
using System.Text.Json;

namespace Rowles.LeanCorpus.Index.Migration;

/// <summary>
/// Plans and executes LeanCorpus codec migrations.
/// </summary>
public static class IndexCodecMigrator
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
    /// Builds a deterministic codec migration plan for <paramref name="directory"/>.
    /// </summary>
    /// <param name="directory">The index directory.</param>
    /// <param name="options">Migration options.</param>
    /// <returns>The migration plan.</returns>
    public static IndexCodecMigrationPlan Plan(MMapDirectory directory, IndexCodecMigrationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(directory);

        var sw = Stopwatch.StartNew();
        using var activity = LeanCorpusActivitySource.Source.StartActivity(LeanCorpusActivitySource.CodecMigrationPlan);
        IndexCodecMigrationPlan? plan = null;
        var succeeded = false;
        try
        {
            plan = PlanCore(directory, options);
            succeeded = true;
            return plan;
        }
        finally
        {
            sw.Stop();
            activity?.SetTag("operation.succeeded", succeeded);
            if (plan is not null)
            {
                activity?.SetTag("index.segment_count", plan.Inventory.Segments.Count);
                activity?.SetTag("index.migration.action_count", plan.Actions.Count);
                activity?.SetTag("index.migration.can_execute", plan.CanExecute);
                activity?.SetTag("index.issue_count", plan.Issues.Count);
            }

            LeanCorpusMaintenanceMetrics.RecordCodecMigrationPlan(sw.Elapsed, succeeded);
        }
    }

    private static IndexCodecMigrationPlan PlanCore(MMapDirectory directory, IndexCodecMigrationOptions? options)
    {
        options ??= new IndexCodecMigrationOptions();

        var catalog = options.Catalog ?? throw new ArgumentException("The codec catalogue cannot be null.", nameof(options));
        var inventory = IndexFormatInspector.Inspect(directory, new IndexFormatInspectionOptions { Catalog = catalog });
        return PlanCore(inventory, catalog);
    }

    internal static IndexCodecMigrationPlan Plan(IndexFormatInventory inventory)
        => Plan(inventory, CodecCatalog.Default);

    internal static IndexCodecMigrationPlan Plan(IndexFormatInventory inventory, CodecCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(catalog);

        return PlanCore(inventory, catalog);
    }

    private static IndexCodecMigrationPlan PlanCore(IndexFormatInventory inventory, CodecCatalog catalog)
    {
        // A file of a segment that no commit names is deleted after the migration and may be incomplete,
        // so it is neither converted nor allowed to stop the conversion of the rest.
        var retainedSegmentIds = IndexRecovery.GetRetainedSegmentIds(inventory.DirectoryPath);
        var retained = inventory.OrphanFiles.ToLookup(file => SegmentFileSet.IsOwnedByAnySegment(file.FileName, retainedSegmentIds));
        var lifecycleIssues = InspectQuantisedLifecycle(
            inventory.Segments.SelectMany(static segment => segment.Files).Concat(retained[true]), inventory.DirectoryPath, catalog);
        var actions = new List<IndexCodecMigrationAction>();
        AddActions(inventory.Segments.SelectMany(static segment => segment.Files), catalog, actions);
        AddActions(retained[false].Where(file => !SegmentFileSet.TryGetSegmentId(file.FileName, catalog, out _)), catalog, actions);

        for (int i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            bool requiresLegacyPresenceReconstruction = action.FromVersion == 1 &&
                action.FormatId is "leancorpus.vectors.float32" or "leancorpus.vectors.quantised";
            bool requiresQuantisedV2Validation = action.FromVersion == 2 &&
                action.FormatId == "leancorpus.vectors.quantised";
            if (!requiresLegacyPresenceReconstruction && !requiresQuantisedV2Validation)
                continue;
            try
            {
                using var directory = new MMapDirectory(inventory.DirectoryPath);
                using ISegmentFileSource files = action.CompoundFileName is null
                    ? new LooseSegmentFileSource(directory, action.SegmentId ?? throw new InvalidDataException("Vector migration requires owning segment metadata."))
                    : new CompoundSegmentFileSource(directory, action.SegmentId!);
                if (requiresLegacyPresenceReconstruction)
                    _ = ReconstructVectorPresence(inventory.DirectoryPath, action, files.OpenInput);
                else
                    ValidateQuantisedVectorV2(inventory.DirectoryPath, action, files.OpenInput);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException or JsonException)
            {
                actions[i] = action with { CanExecute = false, ReasonCannotExecute = exception.Message };
            }
        }

        return new IndexCodecMigrationPlan
        {
            Inventory = inventory,
            Actions = actions,
            CanExecute = actions.All(static action => action.CanExecute) && lifecycleIssues.Count == 0,
            Issues = inventory.Issues.Concat(lifecycleIssues).ToArray()
        };
    }

    private static List<IndexCheckIssue> InspectQuantisedLifecycle(
        IEnumerable<CodecFileInventory> files, string directoryPath, CodecCatalog catalog)
    {
        var issues = new List<IndexCheckIssue>();
        foreach (var file in files.Where(static file => file.FormatId == "leancorpus.vectors.quantised"))
        {
            try
            {
                using var directory = new MMapDirectory(directoryPath);
                using ISegmentFileSource? source = file.CompoundFileName is null ? null
                    : new CompoundSegmentFileSource(directory, file.SegmentId!);
                using var reader = QuantisedVectorReader.Open(source is null
                    ? new IndexInput(Path.Combine(directoryPath, file.FileName))
                    : source.OpenInput(file.FileName));
                var descriptor = catalog.GetFile(file.FormatId!);
                var target = QuantisedVectorLifecyclePolicy.Identity(descriptor.WritableFormatVersion ?? 0,
                    QuantisedVectorStorageKind.LegacyInt8);
                var decision = descriptor.Evaluate(CodecLifecycleOperation.Migrate, reader.LifecycleIdentity, target);
                if (!decision.IsAllowed)
                    issues.Add(new IndexCheckIssue
                    {
                        Severity = IndexCheckSeverity.Error,
                        Code = IndexCheckIssueCodes.ReadOnlyRetiredCodec,
                        Message = $"ReadOnlyRetired: {decision.ReasonCode}: {decision.Explanation}",
                        FileName = file.FileName, SegmentId = file.SegmentId, IsRepairable = false,
                        SuggestedActions = ["Rebuild from original documents and embeddings into a separate Float32 index."]
                    });
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or OverflowException)
            {
                issues.Add(new IndexCheckIssue
                {
                    Severity = IndexCheckSeverity.Error, Code = IndexCheckIssueCodes.CodecSemanticValidationFailure,
                    Message = exception.Message, FileName = file.FileName, SegmentId = file.SegmentId, IsRepairable = false
                });
            }
        }
        return issues;
    }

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

        if (recoveredPublication)
        {
            return new IndexCodecMigrationResult
            {
                Succeeded = true,
                DryRun = false,
                SourceDirectory = directory.DirectoryPath,
                StagingDirectory = options.StagingDirectory,
                ExecutedActions = [],
                ValidationResult = null,
                Issues = plan.Issues
            };
        }

        if (plan.Actions.Count == 0)
        {
            return new IndexCodecMigrationResult
            {
                Succeeded = true,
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
                CleanupTemporaryFiles(targetDirectory, options.Catalog);
                MaterialiseCompoundMembers(targetDirectory, plan.Actions);

                var rewrittenTargetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var rewrittenCoordinatedFamilies = new HashSet<string>(StringComparer.Ordinal);
                foreach (var action in plan.Actions)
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
                MigrateSegmentSidecars(targetDirectory, segmentIdMap, rewrittenTargetPaths, options.Catalog);
                RepackMigratedCompoundSegments(targetDirectory, plan.Actions, segmentIdMap, options.Catalog);
                foreach (string segmentId in segmentIdMap.Values)
                {
                    var segment = SegmentInfo.ReadFrom(Path.Combine(targetDirectory, segmentId + ".seg"));
                    if (segmentsWithoutVersions.Contains(segmentId) && !IsOrderedAsSearched(targetDirectory, segment, options.Catalog))
                        segment = segment.DeepCopy(keepIndexSort: false);
                    Indexer.SegmentFlusher.RefreshSegmentSize(segment, targetDirectory, options.Catalog);
                }

                WriteMigratedCommit(targetDirectory, plan, segmentIdMap, newCommitGeneration);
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

    private static bool TryDeleteStagingDirectory(string stagingDirectory, out IndexCheckIssue issue)
    {
        try
        {
            FileOpenRetry.DeleteDirectory(stagingDirectory, recursive: true);
            issue = null!;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issue = new IndexCheckIssue
            {
                Severity = IndexCheckSeverity.Warning,
                Code = IndexCheckIssueCodes.MigrationStagingCleanupFailed,
                Message = $"Migrated index was published, but staging directory '{stagingDirectory}' could not be removed: {ex.Message}",
                IsRepairable = true,
                SuggestedActions = IndexRepairRecommendations.ForIssue(IndexCheckIssueCodes.MigrationStagingCleanupFailed)
            };
            return true;
        }
    }

    private static void TryRemoveStaging(IndexMigrationMarker marker)
    {
        try { MigrationStaging.RemoveIfOwned(marker); }
        catch (Exception ex) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "migrator directory delete"); }
    }

    private static void TryDeleteFile(string path)
    {
        try { FileOpenRetry.Delete(path); }
        catch (Exception ex) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "migrator file delete"); }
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

    private static string ResolveStagingDirectory(string sourceDirectory, string? requestedStagingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(requestedStagingDirectory))
            return Path.GetFullPath(requestedStagingDirectory);

        return MigrationStaging.NewPath(sourceDirectory);
    }

    private static void PrepareStagingDirectory(string sourceDirectory, string stagingDirectory, string owner)
    {
        if (FileOpenRetry.DirectoryExists(stagingDirectory))
            throw new IOException($"Staging directory '{stagingDirectory}' already exists.");

        FileOpenRetry.CreateDirectory(stagingDirectory);
        MigrationStaging.Claim(stagingDirectory, owner);
        foreach (var file in FileOpenRetry.EnumerateFiles(sourceDirectory, "*"))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, "write.lock", StringComparison.Ordinal) ||
                string.Equals(name, IndexMigrationRecovery.MarkerFileName, StringComparison.Ordinal))
            {
                continue;
            }

            FileOpenRetry.Copy(file, Path.Combine(stagingDirectory, name), overwrite: false);
        }
    }

    private static Dictionary<string, string> BuildSegmentIdMap(IReadOnlyList<IndexCodecMigrationAction> actions, int sourceCommitGeneration)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var action in actions)
        {
            if (action.SegmentId is null || map.ContainsKey(action.SegmentId))
                continue;

            map[action.SegmentId] = $"{action.SegmentId}_migrated_{sourceCommitGeneration}";
        }

        return map;
    }

    private static string GetTargetFileName(string sourceFileName, string? segmentId, IReadOnlyDictionary<string, string> segmentIdMap)
    {
        if (segmentId is null || !segmentIdMap.TryGetValue(segmentId, out var newSegmentId))
            return sourceFileName;

        if (!SegmentFileSet.IsOwnedFileName(segmentId, sourceFileName))
            return sourceFileName;

        return newSegmentId + sourceFileName.Substring(segmentId.Length);
    }

    private static void CleanupTemporaryFiles(string directoryPath, CodecCatalog catalog)
    {
        foreach (var tmpFile in FileOpenRetry.EnumerateFiles(directoryPath, "*"))
        {
            if (SegmentFileSet.IsTemporaryFileName(Path.GetFileName(tmpFile), catalog))
                TryDeleteFile(tmpFile);
        }
    }

    /// <summary>Returns the new names of the segments that were written before 4.3, which recorded no format versions.</summary>
    private static HashSet<string> FindSegmentsWithoutVersions(string targetDirectory, IReadOnlyDictionary<string, string> segmentIdMap)
    {
        var segments = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (oldSegmentId, newSegmentId) in segmentIdMap)
        {
            var path = Path.Combine(targetDirectory, oldSegmentId + ".seg");
            if (FileOpenRetry.FileExists(path) && SegmentInfo.ReadFrom(path).FormatVersions is null)
                segments.Add(newSegmentId);
        }

        return segments;
    }

    /// <summary>
    /// Whether a segment's index sort is the order in which searches sort. Migration records format versions, and with
    /// those a search trusts the order and stops early, so an older order that differs must not be kept (ADR067).
    /// </summary>
    private static bool IsOrderedAsSearched(string targetDirectory, SegmentInfo segment, CodecCatalog catalog)
    {
        if (segment.IndexSortFields is not { Count: 1 } fields
            || !IndexSort.TryParseSerialisedField(fields[0], out var sort)
            || sort.Type == Search.Scoring.SortFieldType.DocId)
            return true;

        using var directory = new MMapDirectory(targetDirectory);
        using var reader = new SegmentReader(directory, segment, catalog);
        return reader.IsOrderedAsSearched(sort);
    }

    private static void MigrateSegmentSidecars(
        string targetDirectory,
        IReadOnlyDictionary<string, string> segmentIdMap,
        HashSet<string> rewrittenTargetPaths,
        CodecCatalog catalog)
    {
        foreach (var (oldSegmentId, newSegmentId) in segmentIdMap)
        {
            var oldSegPath = Path.Combine(targetDirectory, oldSegmentId + ".seg");
            if (FileOpenRetry.FileExists(oldSegPath))
            {
                var info = SegmentInfo.ReadFrom(oldSegPath);
                var newInfo = new SegmentInfo
                {
                    SegmentId = newSegmentId,
                    DocCount = info.DocCount,
                    LiveDocCount = info.LiveDocCount,
                    TotalBytes = info.TotalBytes,
                    CodecBytes = new Dictionary<string, long>(info.CodecBytes, StringComparer.Ordinal),
                    CommitGeneration = info.CommitGeneration,
                    IsCompoundFile = info.IsCompoundFile,
                    PositionContract = info.PositionContract,
                    MarksEveryBlock = info.MarksEveryBlock,
                    FieldNames = info.FieldNames,
                    IndexSortFields = info.IndexSortFields,
                    VectorFields = info.VectorFields,
                    SpatialFields = info.SpatialFields,
                    DelGeneration = info.DelGeneration,
#pragma warning disable CS0618 // Deprecated sequence ranges stay supported until 5.0 (ADR061).
                    MinSequenceNumber = info.MinSequenceNumber,
                    MaxSequenceNumber = info.MaxSequenceNumber,
#pragma warning restore CS0618
                    EarliestSoftDeleteTimestamp = info.EarliestSoftDeleteTimestamp
                };
                newInfo.WriteTo(Path.Combine(targetDirectory, newSegmentId + ".seg"));
            }

            foreach (var oldFile in FindSegmentFiles(targetDirectory, oldSegmentId, catalog))
            {
                var fileName = Path.GetFileName(oldFile);
                var newFileName = newSegmentId + fileName.Substring(oldSegmentId.Length);
                var newPath = Path.Combine(targetDirectory, newFileName);

                if (FileOpenRetry.FileExists(newPath) ||
                    rewrittenTargetPaths.Contains(newPath) ||
                    fileName.EndsWith(".seg", StringComparison.Ordinal))
                {
                    TryDeleteFile(oldFile);
                }
                else
                {
                    FileOpenRetry.Move(oldFile, newPath, overwrite: false);
                }
            }
        }
    }

    private static void MaterialiseCompoundMembers(string targetDirectory, IReadOnlyList<IndexCodecMigrationAction> actions)
    {
        var compoundFiles = actions
            .Where(static action => !string.IsNullOrEmpty(action.CompoundFileName))
            .Select(static action => action.CompoundFileName!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (compoundFiles.Length == 0)
            return;

        using var directory = new MMapDirectory(targetDirectory);
        foreach (var compoundFileName in compoundFiles)
        {
            using var compound = CompoundFileReader.Open(directory, compoundFileName);
            foreach (var memberName in compound.FileNames)
            {
                var destination = Path.Combine(targetDirectory, memberName);
                if (FileOpenRetry.FileExists(destination))
                    continue;

                var temporary = destination + ".tmp";
                try
                {
                    using var input = compound.OpenInput(directory, memberName);
                    using (var output = new IndexOutput(temporary, durable: true))
                    {
                        long remaining = input.Length;
                        while (remaining > 0)
                        {
                            int count = (int)Math.Min(64 * 1024, remaining);
                            output.WriteBytes(input.BorrowSpan(count));
                            remaining -= count;
                        }
                    }
                    FileOpenRetry.Move(temporary, destination, overwrite: false);
                }
                catch
                {
                    TryDeleteTemporaryFile(temporary);
                    throw;
                }
            }
        }
    }

    private static void RepackMigratedCompoundSegments(
        string targetDirectory,
        IReadOnlyList<IndexCodecMigrationAction> actions,
        IReadOnlyDictionary<string, string> segmentIdMap,
        CodecCatalog catalog)
    {
        foreach (var sourceSegmentId in actions
                     .Where(static action => !string.IsNullOrEmpty(action.CompoundFileName) && action.SegmentId is not null)
                     .Select(static action => action.SegmentId!)
                     .Distinct(StringComparer.Ordinal))
        {
            var targetSegmentId = segmentIdMap.TryGetValue(sourceSegmentId, out var mapped) ? mapped : sourceSegmentId;
            _ = SegmentFileSet.Pack(targetDirectory, targetSegmentId, catalog, Diagnostics.CompoundPackOrigin.Migration);
        }
    }

    private static IEnumerable<string> FindSegmentFiles(
        string directoryPath,
        string segmentId,
        CodecCatalog catalog)
        => SegmentFileSet.Enumerate(directoryPath, segmentId, catalog)
            .FileNames
            .Select(fileName => Path.Combine(directoryPath, fileName));

    private static void WriteMigratedCommit(
        string targetDirectory,
        IndexCodecMigrationPlan plan,
        IReadOnlyDictionary<string, string> segmentIdMap,
        int newGeneration)
    {
        if (plan.Inventory.SegmentStates.Count != plan.Inventory.SegmentIds.Count)
            throw new InvalidDataException("The selected commit's segment state could not be fully resolved for migration.");

        var segmentIds = new List<string>(plan.Inventory.SegmentIds.Count);
        var segmentStates = new List<SegmentCommitState>(plan.Inventory.SegmentIds.Count);
        for (int i = 0; i < plan.Inventory.SegmentIds.Count; i++)
        {
            string segId = plan.Inventory.SegmentIds[i];
            segmentIds.Add(segmentIdMap.TryGetValue(segId, out var newId) ? newId : segId);
            var sourceState = plan.Inventory.SegmentStates[i];
            segmentStates.Add(new SegmentCommitState
            {
                SegmentId = segmentIds[^1],
                DelGeneration = sourceState.DelGeneration,
                LiveDocCount = sourceState.LiveDocCount,
                EarliestSoftDeleteTimestamp = sourceState.EarliestSoftDeleteTimestamp,
                MetadataChecksum = SegmentInfo.ReadFrom(Path.Combine(targetDirectory, segmentIds[^1] + ".seg")).MetadataChecksum
            });
        }

        var commitData = new CommitData
        {
            Segments = segmentIds,
            SegmentStates = segmentStates,
            Generation = newGeneration,
            ContentToken = plan.Inventory.ContentToken ?? 0,
            // Migration rewrites codecs, not terms, so the analysis identities carry over unchanged.
            FieldAnalysisIdentities = plan.Inventory.FieldAnalysisIdentities is null
                ? null
                : new Dictionary<string, string>(plan.Inventory.FieldAnalysisIdentities, StringComparer.Ordinal)
        };
        var json = JsonSerializer.Serialize(commitData, LeanCorpusJsonContext.Default.CommitData);
        var content = CommitFileFormat.Wrap(json);
        var commitPath = Path.Combine(targetDirectory, $"segments_{newGeneration}");
        IndexAtomicFileWriter.WriteText(commitPath, content, durable: true);
    }

    private static void CopyMigratedStats(string sourceDirectory, string targetDirectory, int sourceGeneration, int newGeneration)
    {
        var sourceStats = Path.Combine(sourceDirectory, $"stats_{sourceGeneration}.json");
        if (!FileOpenRetry.FileExists(sourceStats))
            return;

        var targetStats = Path.Combine(targetDirectory, $"stats_{newGeneration}.json");
        IndexAtomicFileWriter.Write(targetStats, durable: true, stream =>
        {
            using var source = FileOpenRetry.OpenReadDelete(sourceStats);
            source.CopyTo(stream);
        });
    }

    private static void PublishStagingFiles(
        string sourceDirectory,
        string stagingDirectory,
        int newCommitGeneration)
    {
        // Publish data files and sidecars first. The new commit is the only
        // visibility boundary, so it must be durably renamed after every file it
        // references. Source files absent from staging remain intact until then.
        var stagingFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in FileOpenRetry.EnumerateFiles(stagingDirectory, "*"))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, IndexMigrationRecovery.MarkerFileName, StringComparison.Ordinal) || MigrationStaging.IsOwnerFile(name))
                continue;
            stagingFiles.Add(name);
        }

        var newCommitName = $"segments_{newCommitGeneration}";
        if (!stagingFiles.Contains(newCommitName))
            throw new InvalidDataException($"Staging directory '{stagingDirectory}' has no migrated commit '{newCommitName}'.");

        foreach (var name in stagingFiles)
        {
            if (string.Equals(name, newCommitName, StringComparison.OrdinalIgnoreCase))
                continue;

            PublishFileAtomically(
                Path.Combine(stagingDirectory, name),
                Path.Combine(sourceDirectory, name),
                syncDirectory: false);
        }

        DirectoryFsync.Sync(sourceDirectory, strict: true);

        PublishFileAtomically(
            Path.Combine(stagingDirectory, newCommitName),
            Path.Combine(sourceDirectory, newCommitName),
            syncDirectory: true);
    }

    private static void PublishFileAtomically(string sourcePath, string targetPath, bool syncDirectory)
    {
        if (FileOpenRetry.FileExists(targetPath))
        {
            if (!FilesEqual(sourcePath, targetPath))
            {
                throw new IOException(
                    $"Migration cannot replace existing immutable file '{targetPath}' with different staged bytes.");
            }

            DirectoryFsync.SyncFile(targetPath, strict: true);
            if (syncDirectory)
                DirectoryFsync.Sync(Path.GetDirectoryName(targetPath) ?? string.Empty, strict: true);

            return;
        }

        if (FileOpenRetry.DirectoryExists(targetPath))
            throw new IOException($"Migration cannot publish file '{targetPath}' because a directory already exists at that path.");

        IndexAtomicFileWriter.Write(targetPath, durable: true, syncDirectory: syncDirectory, write: stream =>
        {
            using var source = FileOpenRetry.OpenReadDelete(sourcePath);
            source.CopyTo(stream);
        });
    }

    private static bool FilesEqual(string firstPath, string secondPath)
    {
        using var first = FileOpenRetry.OpenReadDelete(firstPath);
        using var second = FileOpenRetry.OpenReadDelete(secondPath);
        if (first.Length != second.Length)
            return false;

        Span<byte> firstBuffer = stackalloc byte[16 * 1024];
        Span<byte> secondBuffer = stackalloc byte[16 * 1024];
        while (true)
        {
            var firstRead = ReadChunk(first, firstBuffer);
            var secondRead = ReadChunk(second, secondBuffer);
            if (firstRead != secondRead)
                return false;
            if (firstRead == 0)
                return true;
            if (!firstBuffer[..firstRead].SequenceEqual(secondBuffer[..secondRead]))
                return false;
        }
    }

    private static int ReadChunk(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static void CleanupMigratedSourceFiles(string sourceDirectory, CodecCatalog catalog)
    {
        // Recovery owns orphan cleanup and routes deletion through MMapDirectory,
        // which honours active file leases and retains files referenced by any
        // retained commit. Migration has no authority to prune older commits.
        _ = IndexRecovery.RecoverLatestCommit(sourceDirectory, cleanupOrphans: true, catalog, beforeMutation: null)
            ?? throw new InvalidDataException($"Published migration at '{sourceDirectory}' has no readable commit.");

        using var directory = new MMapDirectory(sourceDirectory);
        foreach (var filePath in FileOpenRetry.EnumerateFiles(sourceDirectory, "*"))
        {
            var fileName = Path.GetFileName(filePath);
            if (SegmentFileSet.IsTemporaryFileName(fileName, catalog))
                directory.DeleteFile(fileName);
        }
    }

    private static void ExecuteRewrite(
        string targetDirectory,
        IndexCodecMigrationAction action,
        CodecCatalog catalog,
        HashSet<string> rewrittenCoordinatedFamilies,
        IReadOnlyDictionary<string, string> segmentIdMap,
        HashSet<string> rewrittenTargetPaths)
    {
        if (action.Kind is not (IndexCodecMigrationActionKind.Reframe or
            IndexCodecMigrationActionKind.Rewrite or
            IndexCodecMigrationActionKind.CoordinatedRewrite))
            return;

        if (action.FormatId is null || !catalog.TryGetFile(action.FormatId, out var descriptor) || descriptor is null)
            throw new InvalidDataException($"Migration action for '{action.SourcePath}' has no registered codec descriptor.");

        var sourceFileName = action.SourcePath;
        var targetFileName = GetTargetFileName(sourceFileName, action.SegmentId, segmentIdMap);
        var sourcePath = Path.Combine(targetDirectory, sourceFileName);
        var targetPath = Path.Combine(targetDirectory, targetFileName);
        rewrittenTargetPaths.Add(targetPath);

        var behaviour = GetMigrationBehaviour(descriptor, action.FromVersion);
        if (behaviour == CodecMigrationBehaviour.CoordinatedRewrite && action.SegmentId is not null)
        {
            var segmentKey = segmentIdMap.TryGetValue(action.SegmentId, out var newId) ? newId : action.SegmentId;
            if (!rewrittenCoordinatedFamilies.Add($"{descriptor.FamilyId}:{segmentKey}"))
                return;
        }

        var context = new MigrationRewriteContext(
            targetDirectory,
            sourcePath,
            targetPath,
            action,
            descriptor,
            catalog,
            segmentIdMap,
            rewrittenTargetPaths);
        if (behaviour == CodecMigrationBehaviour.CoordinatedRewrite &&
            catalog.TryGetFamily(descriptor.FamilyId, out var family) &&
            family?.MigrationCoordinator is not null)
        {
            RewriteWithFamilyCoordinator(context, family);
            return;
        }

        if (descriptor.MigrationHandler is not null)
        {
            RewriteWithDescriptorHandler(context);
            return;
        }

        if (behaviour == CodecMigrationBehaviour.Reframe)
        {
            CodecRepresentationIdentity? sourceIdentity = null;
            CodecRepresentationIdentity? targetIdentity = null;
            if (context.Descriptor.LifecyclePolicy is not null)
            {
                using var vector = QuantisedVectorReader.Open(context.SourcePath);
                sourceIdentity = vector.LifecycleIdentity;
                targetIdentity = QuantisedVectorLifecyclePolicy.Identity(
                    context.Descriptor.WritableFormatVersion ?? throw new InvalidDataException("Quantised vector codec has no writable target version."),
                    vector.StorageKind);
                var decision = context.Descriptor.Evaluate(CodecLifecycleOperation.Migrate, sourceIdentity, targetIdentity);
                if (!decision.IsAllowed)
                    throw new InvalidOperationException($"{decision.ReasonCode}: {decision.Explanation}");
            }
            ReframeCodecFile(context.SourcePath, context.TargetPath, context.Descriptor, sourceIdentity, targetIdentity);
            return;
        }

        if (BuiltInMigrationWriters.TryGetValue(descriptor.FormatId, out var writer))
        {
            writer(context);
            return;
        }

        throw new InvalidDataException($"No migration writer is registered for codec format '{descriptor.FormatId}'.");
    }

    private static byte[] ReconstructVectorPresence(string directoryPath, IndexCodecMigrationAction action,
        Func<string, IndexInput> openInput)
    {
        string segmentId = action.SegmentId ?? throw new InvalidDataException("Vector migration requires owning segment metadata.");
        var info = SegmentInfo.ReadFrom(Path.Combine(directoryPath, segmentId + ".seg"));
        var field = info.VectorFields.SingleOrDefault(field =>
            Path.GetFileName(action.SourcePath) == Path.GetFileName(action.FormatId == "leancorpus.vectors.float32"
                ? VectorFieldFiles.VectorFile(segmentId, field)
                : VectorFieldFiles.QuantisedVectorFile(segmentId, field)))
            ?? throw new InvalidDataException("Vector migration cannot resolve owning field metadata.");
        if (!field.HasHnsw)
            throw new InvalidDataException($"UnsupportedMigrationPath: v1 vector field '{field.FieldName}' has no persisted HNSW presence; dense contents cannot reconstruct presence.");

        using (var input = openInput(action.SourcePath))
        using (var frame = CodecFileReader.OpenSupported(input, action.FormatId == "leancorpus.vectors.float32" ? VectorCodecFiles.Float32 : VectorCodecFiles.Quantised))
            frame.ValidateChecksum();
        using (var input = openInput(VectorFieldFiles.HnswFile(segmentId, field)))
        using (var frame = CodecFileReader.OpenSupported(input, VectorCodecFiles.Hnsw))
            frame.ValidateChecksum();

        using var vector = action.FormatId == "leancorpus.vectors.float32" ? VectorReader.Open(openInput(action.SourcePath)) : null;
        using var quantised = action.FormatId == "leancorpus.vectors.quantised" ? QuantisedVectorReader.Open(openInput(action.SourcePath)) : null;
        int docCount = vector?.VectorCount ?? quantised!.DocCount;
        int dimension = vector?.Dimension ?? quantised!.Dimension;
        if (docCount != info.DocCount || dimension != field.Dimension ||
            (quantised is not null && quantised.Quantisation != field.Quantisation))
            throw new InvalidDataException("Vector body does not match owning segment metadata.");
        IVectorSource source = vector is not null ? new VectorReaderSource(vector) : new QuantisedVectorSource(quantised!);
        using var graph = Codecs.Hnsw.HnswReader.Read(openInput(VectorFieldFiles.HnswFile(segmentId, field)),
            source, field.Normalised, docIdRemap: null);
        int[] docIds = graph.GetNodesAtLevel(0).ToArray();
        if (docIds.Length != graph.NodeCount)
            throw new InvalidDataException("HNSW base membership does not match its declared node count.");
        byte[] presence = VectorPresence.Create(docCount, docIds);
        for (int level = 1; level < graph.LevelCount; level++)
            foreach (int docId in graph.GetNodesAtLevel(level))
                if ((uint)docId >= (uint)docCount || !graph.ContainsNode(docId))
                    throw new InvalidDataException("HNSW upper-level membership is outside vector presence.");
        return presence;
    }

    private static void RewriteVectorPresence(MigrationRewriteContext context)
    {
        byte[] presence = ReconstructVectorPresence(context.TargetDirectory, context.Action,
            name => new IndexInput(Path.Combine(context.TargetDirectory, name)));
        using var input = new IndexInput(context.SourcePath);
        using var frame = CodecFileReader.OpenSupported(input, context.Descriptor);
        frame.ValidateChecksum();
        if (frame.FormatVersion != 1)
            throw new InvalidDataException("Vector presence rewrite requires a v1 body.");
        using var body = frame.OpenBodyInput();
        byte[] header = new byte[9];
        body.ReadBytes(header);
        CodecFileWriter.WriteAtomically(context.TargetPath, context.Descriptor, durable: true, output =>
        {
            output.WriteBytes(header, 0, header.Length);
            output.WriteBytes(presence, 0, presence.Length);
            byte[] buffer = new byte[64 * 1024];
            while (body.Position < body.Length)
            {
                int length = (int)Math.Min(buffer.Length, body.Length - body.Position);
                body.ReadBytes(buffer.AsSpan(0, length));
                output.WriteBytes(buffer, 0, length);
            }
        });
    }

    private static void ValidateQuantisedVectorV2(
        string directoryPath,
        IndexCodecMigrationAction action,
        Func<string, IndexInput> openInput)
    {
        string segmentId = action.SegmentId ?? throw new InvalidDataException("Vector migration requires owning segment metadata.");
        SegmentInfo info = SegmentInfo.ReadFrom(Path.Combine(directoryPath, segmentId + ".seg"));
        string fileName = Path.GetFileName(action.SourcePath);
        VectorFieldInfo field = info.VectorFields.SingleOrDefault(candidate =>
            fileName == Path.GetFileName(VectorFieldFiles.QuantisedVectorFile(segmentId, candidate)))
            ?? throw new InvalidDataException("Vector migration cannot resolve owning field metadata.");

        using (var input = openInput(action.SourcePath))
        using (var frame = CodecFileReader.OpenSupported(input, VectorCodecFiles.Quantised))
        {
            frame.ValidateChecksum();
            if (frame.FormatVersion != 2)
                throw new InvalidDataException("Quantised vector v2 migration preflight requires a v2 body.");
        }

        using var quantised = QuantisedVectorReader.Open(openInput(action.SourcePath));
        if (!quantised.HasPersistedPresence || quantised.DocCount != info.DocCount ||
            quantised.Dimension != field.Dimension || quantised.Quantisation != field.Quantisation)
            throw new InvalidDataException("Quantised vector body does not match owning segment metadata.");
    }

    private static void RewriteQuantisedVector(MigrationRewriteContext context)
    {
        using var input = new IndexInput(context.SourcePath);
        using var frame = CodecFileReader.OpenSupported(input, context.Descriptor);
        frame.ValidateChecksum();
        if (frame.FormatVersion is not (1 or 2) || context.Action.FromVersion != frame.FormatVersion)
            throw new InvalidDataException("Tagged quantised vector migration requires a v1 or v2 source body.");

        using var body = frame.OpenBodyInput();
        byte[] header = new byte[9];
        body.ReadBytes(header);
        int docCount = BinaryPrimitives.ReadInt32LittleEndian(header);
        int dimension = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(sizeof(int)));
        var quantisation = (VectorQuantisation)header[8];
        if (docCount < 0 || dimension <= 0)
            throw new InvalidDataException("Quantised vector file contains an invalid document count or dimension.");
        QuantisedVectorStorageKind storageKind = quantisation switch
        {
            VectorQuantisation.Int8 => QuantisedVectorStorageKind.LegacyInt8,
            VectorQuantisation.BBQ => QuantisedVectorStorageKind.LegacyBbqSign,
            _ => throw new InvalidDataException($"Unsupported quantisation type {quantisation} in .vq file.")
        };

        byte[] presence;
        if (frame.FormatVersion == 1)
        {
            presence = ReconstructVectorPresence(context.TargetDirectory, context.Action,
                name => new IndexInput(Path.Combine(context.TargetDirectory, name)));
        }
        else
        {
            long position = body.Position;
            presence = VectorPresence.Read(body, docCount, ref position, body.Length);
            body.Seek(position);
        }

        using (var quantised = QuantisedVectorReader.Open(new IndexInput(context.SourcePath)))
        {
            if (quantised.DocCount != docCount || quantised.Dimension != dimension || quantised.Quantisation != quantisation)
                throw new InvalidDataException("Quantised vector source body is internally inconsistent.");
        }

        CodecFileWriter.WriteMigratedAtomically(context.TargetPath, context.Descriptor,
            QuantisedVectorLifecyclePolicy.Identity(frame.FormatVersion, storageKind),
            QuantisedVectorLifecyclePolicy.Identity(context.Descriptor.CurrentFormatVersion!.Value, storageKind),
            durable: true, output =>
        {
            output.WriteBytes(header, 0, header.Length);
            output.WriteBytes(presence, 0, presence.Length);
            output.WriteByte((byte)storageKind);
            byte[] buffer = new byte[64 * 1024];
            while (body.Position < body.Length)
            {
                int length = (int)Math.Min(buffer.Length, body.Length - body.Position);
                body.ReadBytes(buffer.AsSpan(0, length));
                output.WriteBytes(buffer, 0, length);
            }
        });
    }

    private static void RewriteTermDictionary(string sourcePath, string targetPath)
    {
        List<(string Term, long Offset)> allTerms;
        using (var reader = TermDictionaryReader.Open(sourcePath))
            allTerms = reader.EnumerateAllTerms();

        var offsets = new Dictionary<string, long>(allTerms.Count, StringComparer.Ordinal);
        foreach (var (term, offset) in allTerms)
            offsets[term] = offset;

        var sorted = new List<string>(offsets.Keys);
        sorted.Sort(StringComparer.Ordinal);
        try
        {
            TermDictionaryWriter.Write(targetPath, sorted, offsets, durable: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw new InvalidDataException($"Cannot rewrite term dictionary '{sourcePath}': {ex.Message}", ex);
        }
    }

    private static void RewritePostings(string targetDirectory, IndexCodecMigrationAction action, IReadOnlyDictionary<string, string> segmentIdMap, CodecCatalog catalog)
    {
        if (action.SegmentId is null)
            throw new InvalidDataException($"Postings action for '{action.SourcePath}' has no segment ID.");

        var sourceSegmentId = action.SegmentId;
        if (!segmentIdMap.TryGetValue(sourceSegmentId, out var targetSegmentId))
            targetSegmentId = sourceSegmentId;

        var sourceBase = Path.Combine(targetDirectory, sourceSegmentId);
        var targetBase = Path.Combine(targetDirectory, targetSegmentId);

        var normsData = NormsReader.Read(sourceBase + ".nrm");

        var posPath = targetBase + ".pos";
        var dicPath = targetBase + ".dic";
        var temporaryPosPath = posPath + ".tmp";
        var temporaryDicPath = dicPath + ".tmp";

        var postingsOffsets = new Dictionary<string, long>(StringComparer.Ordinal);
        var termList = new List<string>();

        try
        {
            // Open input and output together so lazy enumeration can stream.
            using (var dictionary = TermDictionaryReader.Open(sourceBase + ".dic"))
            using (var input = new IndexInput(sourceBase + ".pos"))
            {
                _ = PostingsEnum.ValidateFileHeader(input);

                using var output = new IndexOutput(temporaryPosPath, durable: true);
                var descriptor = catalog.GetFile("leancorpus.postings.data");
                using var frame = CodecFileWriter.Begin(output, descriptor);
                var bodyOutput = frame.Output;
                using var blockWriter = new BlockPostingsWriter(bodyOutput);

                foreach (var (term, offset) in dictionary.EnumerateTerms())
                {
                    var postings = ReadPostingRows(input, offset);
                    termList.Add(term);

                    bool hasFreqs = postings.Any(static p => p.Frequency != 1);
                    bool hasPositions = postings.Any(static p => p.Positions.Length > 0);
                    bool hasPayloads = postings.Any(static p => p.Payloads.Any(static pl => pl.Length > 0));

                    string fieldName = QualifiedTermHelpers.GetFieldName(term).ToString();
                    normsData.Norms.TryGetValue(fieldName, out var fieldNormBytes);

                    long bodyOffset = bodyOutput.Position;
                    blockWriter.StartTerm();
                    foreach (var posting in postings)
                    {
                        int docId = posting.DocId;
                        byte norm = fieldNormBytes is not null && (uint)docId < (uint)fieldNormBytes.Length
                            ? fieldNormBytes[docId]
                            : (byte)0;
                        blockWriter.AddPosting(docId, hasFreqs ? posting.Frequency : 1, norm);
                    }
                    var metadata = blockWriter.FinishTerm();

                    if (hasPositions)
                        WritePositionRows(bodyOutput, postings, hasPayloads);

                    long metadataOffset = bodyOutput.Position;
                    postingsOffsets[term] = metadataOffset;
                    bodyOutput.WriteInt64(bodyOffset);
                    bodyOutput.WriteInt32(metadata.DocFreq);
                    bodyOutput.WriteInt64(metadata.SkipOffset);
                    bodyOutput.WriteBoolean(hasFreqs);
                    bodyOutput.WriteBoolean(hasPositions);
                    bodyOutput.WriteBoolean(hasPayloads);
                }
                frame.Complete();
            }
            // dictionary and input are now disposed, MMF handles released.

            // Terms are in FST sorted byte order; TermDictionaryWriter re-encodes + re-sorts.
            TermDictionaryWriter.Write(temporaryDicPath, termList, postingsOffsets);
            FileOpenRetry.Move(temporaryPosPath, posPath, overwrite: true);
            FileOpenRetry.Move(temporaryDicPath, dicPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPosPath);
            TryDeleteTemporaryFile(temporaryDicPath);
            throw;
        }
    }

    private static int? ExpectedSegmentDocumentCount(MigrationRewriteContext context)
    {
        if (context.Action.SegmentId is not string segmentId)
            return null;

        string segmentInfoPath = Path.Combine(context.TargetDirectory, segmentId + ".seg");
        return FileOpenRetry.FileExists(segmentInfoPath)
            ? SegmentInfo.ReadFrom(segmentInfoPath).DocCount
            : null;
    }

    private static void RewriteNumericDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        // Single pass: enumerate once into memory, so the MMF handle releases
        // before the Move. Two-pass enumeration opens IndexInput twice on the
        // same file, causing LLIDX040 on Windows.
        var allFields = NumericDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values, _) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = new Dictionary<string, double[]>(allFields.Count, StringComparer.Ordinal);
        var presence = new Dictionary<string, IReadOnlyCollection<int>>(allFields.Count, StringComparer.Ordinal);
        foreach (var (fieldName, fieldValues, fieldPresence) in allFields)
        {
            fields.Add(fieldName, fieldValues);
            if (fieldPresence is not null)
                presence.Add(fieldName, fieldPresence.ToHashSet());
        }

        NumericDocValuesWriter.Write(targetPath, fields, maxDocCount, presence, durable: true);
    }

    private static void RewriteSortedDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var allFields = SortedDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = allFields.ToDictionary(
            static field => field.Name,
            static field => field.Values,
            StringComparer.Ordinal);
        SortedDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void RewriteNorms(string sourcePath, string targetPath)
    {
        // Single pass: enumerate once into memory, so the MMF handle releases
        // before the Move. Two-pass enumeration opens IndexInput twice on the
        // same file, causing LLIDX040 on Windows.
        var allFields = NormsReader.EnumerateFields(sourcePath);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, normBytes, _) in allFields)
            if (normBytes.Length > maxDocCount) maxDocCount = normBytes.Length;

        var fieldNorms = new Dictionary<string, float[]>(allFields.Count, StringComparer.Ordinal);
        var fieldBoosts = new Dictionary<string, float[]>(allFields.Count, StringComparer.Ordinal);
        foreach (var (fieldName, normBytes, boosts) in allFields)
        {
            var norms = new float[normBytes.Length];
            for (int i = 0; i < normBytes.Length; i++)
                norms[i] = normBytes[i] / 255f;
            fieldNorms.Add(fieldName, norms);
            if (boosts is not null)
                fieldBoosts.Add(fieldName, boosts);
        }

        NormsWriter.Write(
            targetPath,
            fieldNorms,
            fieldBoosts.Count == 0 ? null : fieldBoosts,
            docCount: maxDocCount,
            durable: true);
    }

    private static void RewriteSortedSetDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var allFields = SortedSetDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = allFields.ToDictionary(
            static field => field.Name,
            static field => field.Values,
            StringComparer.Ordinal);
        SortedSetDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void RewriteSortedNumericDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var allFields = SortedNumericDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = allFields.ToDictionary(
            static field => field.Name,
            static field => field.Values,
            StringComparer.Ordinal);
        SortedNumericDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void RewriteBinaryDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var allFields = BinaryDocValuesReader.EnumerateFields(sourcePath, expectedDocumentCount);
        if (allFields.Count == 0)
            return;

        int maxDocCount = 0;
        foreach (var (_, values) in allFields)
            if (values.Length > maxDocCount) maxDocCount = values.Length;

        var fields = allFields.ToDictionary(
            static field => field.Name,
            static field => field.Values,
            StringComparer.Ordinal);
        BinaryDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void RewriteInt64DocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var (fields, bitmaps) = Int64DocValuesReader.Read(sourcePath, expectedDocumentCount);
        if (fields.Count == 0)
            return;

        int maxDocCount = fields.Values.Max(static values => values.Length);
        var presence = new Dictionary<string, IReadOnlyCollection<int>>(bitmaps.Count, StringComparer.Ordinal);
        foreach (var (fieldName, bitmap) in bitmaps)
        {
            if (bitmap is not null)
                presence.Add(fieldName, bitmap.ToHashSet());
        }

        Int64DocValuesWriter.Write(targetPath, fields, maxDocCount, presence, durable: true);
    }

    private static void RewriteInt64SortedNumericDocValues(string sourcePath, string targetPath, int? expectedDocumentCount)
    {
        var values = Int64SortedNumericDocValuesReader.Read(sourcePath, expectedDocumentCount);
        if (values.Count == 0)
            return;

        int maxDocCount = values.Values.Max(static fieldValues => fieldValues.Length);
        var fields = values.ToDictionary(
            static field => field.Key,
            static field => field.Value.Select(static docValues => (IReadOnlyList<long>?)docValues).ToArray(),
            StringComparer.Ordinal);
        Int64SortedNumericDocValuesWriter.Write(targetPath, fields, maxDocCount, durable: true);
    }

    private static void ReframeCodecFile(
        string sourcePath,
        string targetPath,
        CodecFileDescriptor descriptor,
        CodecRepresentationIdentity? sourceIdentity,
        CodecRepresentationIdentity? targetIdentity)
    {
        string temporaryPath = targetPath + ".tmp";
        try
        {
            using var input = new IndexInput(sourcePath);
            if (SupportsLegacyFraming(descriptor, CodecLegacyFraming.Headerless))
            {
                WriteReframedFile(temporaryPath, descriptor, sourceIdentity, targetIdentity, bodyOutput =>
                {
                    long remaining = input.Length;
                    while (remaining > 0)
                    {
                        int count = (int)Math.Min(64 * 1024, remaining);
                        bodyOutput.WriteBytes(input.BorrowSpan(count));
                        remaining -= count;
                    }
                });
            }
            else
            {
                using var frame = CodecFileReader.OpenSupported(input, descriptor);
                WriteReframedFile(temporaryPath, descriptor, sourceIdentity, targetIdentity, bodyOutput =>
                {
                    long remaining = frame.BodyLength;
                    while (remaining > 0)
                    {
                        int count = (int)Math.Min(64 * 1024, remaining);
                        bodyOutput.WriteBytes(input.BorrowSpan(count));
                        remaining -= count;
                    }
                });
            }

            FileOpenRetry.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPath);
            throw;
        }
    }

    private static void WriteReframedFile(
        string path,
        CodecFileDescriptor descriptor,
        CodecRepresentationIdentity? sourceIdentity,
        CodecRepresentationIdentity? identity,
        Action<CodecBodyOutput> writeBody)
    {
        if (sourceIdentity is { } source && identity is { } targetIdentity)
            CodecFileWriter.WriteMigratedAtomically(path, descriptor, source, targetIdentity, durable: true, writeBody);
        else if (identity is { } createIdentity)
            CodecFileWriter.WriteAtomically(path, descriptor, createIdentity, durable: true, writeBody);
        else
            CodecFileWriter.WriteAtomically(path, descriptor, durable: true, writeBody);
    }

    private static bool SupportsLegacyFraming(
        CodecFileDescriptor descriptor,
        CodecLegacyFraming framing)
        => descriptor.SupportedVersions.Any(version => (version.LegacyFraming & framing) != 0);

    private static void RewriteFieldLengths(string sourcePath, string targetPath, int expectedDocumentCount)
    {
        if (!FileOpenRetry.FileExists(sourcePath))
            return;

        var allFields = FieldLengthReader.EnumerateFields(sourcePath, expectedDocumentCount);
        var fields = new Dictionary<string, int[]>(allFields.Count, StringComparer.Ordinal);
        foreach (var (fieldName, lengths) in allFields)
            fields.Add(fieldName, lengths);
        FieldLengthWriter.Write(targetPath, fields, durable: true);
    }

    private static List<PostingRow> ReadPostingRows(IndexInput input, long offset)
    {
        using var postings = PostingsEnum.CreateWithPositions(input, offset);
        var rows = new List<PostingRow>(postings.DocFreq);
        while (postings.MoveNext())
        {
            var positions = postings.GetCurrentPositions().ToArray();
            var payloads = new byte[positions.Length][];
            for (int i = 0; i < positions.Length; i++)
                payloads[i] = postings.GetPayload(i).ToArray();
            rows.Add(new PostingRow(postings.DocId, postings.Freq, positions, payloads));
        }

        return rows;
    }

    private static void WritePositionRows(ISequentialIndexOutput output, List<PostingRow> postings, bool hasPayloads)
    {
        foreach (var posting in postings)
        {
            output.WriteVarInt(posting.Positions.Length);
            int previousPosition = 0;
            for (int i = 0; i < posting.Positions.Length; i++)
            {
                output.WriteVarInt(posting.Positions[i] - previousPosition);
                previousPosition = posting.Positions[i];

                if (hasPayloads)
                {
                    var payload = posting.Payloads[i];
                    output.WriteVarInt(payload.Length);
                    if (payload.Length > 0)
                        output.WriteBytes(payload);
                }
            }
        }
    }

    private static void RewriteStoredFields(
        string targetDirectory,
        IndexCodecMigrationAction action,
        IReadOnlyDictionary<string, string> segmentIdMap,
        CodecCatalog catalog)
    {
        if (action.SegmentId is null)
            throw new InvalidDataException($"Stored fields action for '{action.SourcePath}' has no segment ID.");

        var sourceSegmentId = action.SegmentId;
        if (!segmentIdMap.TryGetValue(sourceSegmentId, out var targetSegmentId))
            targetSegmentId = sourceSegmentId;

        var sourceBase = Path.Combine(targetDirectory, sourceSegmentId);
        var targetBase = Path.Combine(targetDirectory, targetSegmentId);

        var info = SegmentInfo.ReadFrom(sourceBase + ".seg");
        var fdtPath = targetBase + ".fdt";
        var fdxPath = targetBase + ".fdx";
        var temporaryFdtPath = fdtPath + ".tmp";
        var temporaryFdxPath = fdxPath + ".tmp";

        try
        {
            using (var reader = StoredFieldsReader.OpenForMigration(
                sourceBase + ".fdt", sourceBase + ".fdx", catalog))
            {
                StoredFieldsWriter.Write(
                    temporaryFdtPath,
                    temporaryFdxPath,
                    info.DocCount,
                    reader.ReadDocumentValues,
                    compression: reader.Compression,
                    catalog: catalog);
            }

            FileOpenRetry.Move(temporaryFdtPath, fdtPath, overwrite: true);
            FileOpenRetry.Move(temporaryFdxPath, fdxPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryFdtPath);
            TryDeleteTemporaryFile(temporaryFdxPath);
            throw;
        }
    }

    private static void RewriteTermVectors(string targetDirectory, IndexCodecMigrationAction action, IReadOnlyDictionary<string, string> segmentIdMap)
    {
        if (action.SegmentId is null)
            throw new InvalidDataException($"Term vectors action for '{action.SourcePath}' has no segment ID.");

        var sourceSegmentId = action.SegmentId;
        if (!segmentIdMap.TryGetValue(sourceSegmentId, out var targetSegmentId))
            targetSegmentId = sourceSegmentId;

        var sourceBase = Path.Combine(targetDirectory, sourceSegmentId);
        var targetBase = Path.Combine(targetDirectory, targetSegmentId);
        var tvdPath = targetBase + ".tvd";
        var tvxPath = targetBase + ".tvx";
        var temporaryTvdPath = tvdPath + ".tmp";
        var temporaryTvxPath = tvxPath + ".tmp";

        try
        {
            using (var reader = TermVectorsReader.OpenForMigration(sourceBase + ".tvd", sourceBase + ".tvx"))
            using (var writer = new TermVectorsStreamWriter(temporaryTvdPath, temporaryTvxPath))
            {
                for (int docId = 0; docId < reader.DocCount; docId++)
                    writer.AddDocument(reader.GetTermVector(docId));
            }

            FileOpenRetry.Move(temporaryTvdPath, tvdPath, overwrite: true);
            FileOpenRetry.Move(temporaryTvxPath, tvxPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryTvdPath);
            TryDeleteTemporaryFile(temporaryTvxPath);
            throw;
        }
    }

    private static void RewriteBkd(string sourcePath, string targetPath)
    {
        var fields = new Dictionary<string, List<(double Value, int DocId)>>(StringComparer.Ordinal);
        using (var reader = BKDReader.Open(sourcePath))
        {
            foreach (string field in reader.FieldNames)
            {
                var points = new List<(double Value, int DocId)>();
                reader.VisitAll(field, (docId, value) => points.Add((value, docId)));
                fields.Add(field, points);
            }
        }

        string temporaryPath = targetPath + ".tmp";
        try
        {
            BKDWriter.Write(temporaryPath, fields);
            FileOpenRetry.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPath);
            throw;
        }
    }

    private static void RewriteInt64Bkd(string sourcePath, string targetPath)
    {
        var fields = new Dictionary<string, List<(long Value, int DocId)>>(StringComparer.Ordinal);
        using (var reader = Int64BKDReader.Open(sourcePath))
        {
            foreach (string field in reader.FieldNames)
            {
                var points = new List<(long Value, int DocId)>();
                reader.VisitAll(field, (docId, value) => points.Add((value, docId)));
                fields.Add(field, points);
            }
        }

        string temporaryPath = targetPath + ".tmp";
        try
        {
            Int64BKDWriter.Write(temporaryPath, fields);
            FileOpenRetry.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPath);
            throw;
        }
    }

    private static void RewriteNumericIndex(string sourcePath, string targetPath)
    {
        Dictionary<string, Dictionary<int, double>> fields;
        using (var input = new IndexInput(sourcePath))
            fields = NumericIndexCodec.ReadDouble(input);
        RewriteSidecar(targetPath, temporaryPath => NumericIndexCodec.WriteDouble(temporaryPath, fields));
    }

    private static void RewriteInt64NumericIndex(string sourcePath, string targetPath)
    {
        Dictionary<string, Dictionary<int, long>> fields;
        using (var input = new IndexInput(sourcePath))
            fields = NumericIndexCodec.ReadInt64(input);
        RewriteSidecar(targetPath, temporaryPath => NumericIndexCodec.WriteInt64(temporaryPath, fields));
    }

    private static void RewriteParentBitSet(string sourcePath, string targetPath)
    {
        var bitSet = ParentBitSet.ReadFrom(sourcePath);
        RewriteSidecar(targetPath, bitSet.WriteTo);
    }

    private static void RewriteLiveDocs(MigrationRewriteContext context)
    {
        if (context.Action.SegmentId is null)
            throw new InvalidDataException($"Live-docs action for '{context.Action.SourcePath}' has no segment ID.");

        var segmentPath = Path.Combine(context.TargetDirectory, context.Action.SegmentId + ".seg");
        var segmentInfo = SegmentInfo.ReadFrom(segmentPath);
        var liveDocs = LiveDocs.Deserialise(context.SourcePath, segmentInfo.DocCount);
        LiveDocs.Serialise(context.TargetPath, liveDocs, durable: true);
    }

    private static void RewriteSidecar(string targetPath, Action<string> write)
    {
        string temporaryPath = targetPath + ".tmp";
        try
        {
            write(temporaryPath);
            FileOpenRetry.Move(temporaryPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteTemporaryFile(temporaryPath);
            throw;
        }
    }


    private static void TryDeleteTemporaryFile(string path)
    {
        try
        {
            FileOpenRetry.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void AddActions(IEnumerable<CodecFileInventory> inventoryFiles, CodecCatalog catalog, List<IndexCodecMigrationAction> actions)
    {
        var files = inventoryFiles.ToArray();
        var coordinated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file.FormatId is null ||
                file.FormatVersion is null ||
                file.CurrentFormatVersion is null ||
                file.IsCurrent ||
                !file.HasValidMagic ||
                !file.IsSupported ||
                !catalog.TryGetFile(file.FormatId, out var descriptor) || descriptor is null)
            {
                continue;
            }

            var behaviour = GetMigrationBehaviour(descriptor, file.FormatVersion);
            if (behaviour == CodecMigrationBehaviour.None)
                continue;

            var actionFiles = new[] { file };
            if (behaviour == CodecMigrationBehaviour.CoordinatedRewrite)
            {
                var key = $"{descriptor.FamilyId}:{file.SegmentId}:{file.CompoundFileName}";
                if (!coordinated.Add(key))
                    continue;

                actionFiles = files
                    .Where(candidate => candidate.FamilyId == descriptor.FamilyId &&
                                        candidate.SegmentId == file.SegmentId &&
                                        candidate.CompoundFileName == file.CompoundFileName)
                    .ToArray();
            }

            bool hasFamilyCoordinator = catalog.TryGetFamily(descriptor.FamilyId, out var family) &&
                                        family?.MigrationCoordinator is not null;
            bool canExecute = behaviour is not CodecMigrationBehaviour.Unsupported
                && (behaviour == CodecMigrationBehaviour.Reframe ||
                    descriptor.MigrationHandler is not null ||
                    hasFamilyCoordinator ||
                    BuiltInMigrationWriters.ContainsKey(descriptor.FormatId));
            string subject = behaviour == CodecMigrationBehaviour.CoordinatedRewrite
                ? $"{descriptor.FamilyId} files for segment '{file.SegmentId}'"
                : file.FileName;
            actions.Add(new IndexCodecMigrationAction
            {
                Kind = !canExecute
                    ? IndexCodecMigrationActionKind.Unsupported
                    : behaviour switch
                    {
                        CodecMigrationBehaviour.Reframe => IndexCodecMigrationActionKind.Reframe,
                        CodecMigrationBehaviour.CoordinatedRewrite => IndexCodecMigrationActionKind.CoordinatedRewrite,
                        _ => IndexCodecMigrationActionKind.Rewrite,
                    },
                SourcePath = file.FileName,
                SourcePaths = actionFiles.Select(static candidate => candidate.FileName).ToArray(),
                TargetPath = null,
                Description = $"Rewrite {subject} from {file.CodecName} v{file.FormatVersion} to v{file.CurrentFormatVersion}.",
                CanExecute = canExecute,
                ReasonCannotExecute = canExecute ? null : $"No migration writer is registered for codec format '{descriptor.FormatId}'.",
                SegmentId = file.SegmentId,
                FileName = file.FileName,
                FormatId = descriptor.FormatId,
                FamilyId = descriptor.FamilyId,
                CompoundFileName = file.CompoundFileName,
                FromVersion = file.Version,
                ToVersion = file.CurrentVersion
            });
        }
    }

    private static CodecMigrationBehaviour GetMigrationBehaviour(CodecFileDescriptor descriptor, int? version)
    {
        if (version is int concreteVersion)
        {
            foreach (var supported in descriptor.SupportedVersions)
            {
                if (supported.Version == concreteVersion)
                    return supported.MigrationBehaviour;
            }
        }

        return descriptor.MigrationBehaviour;
    }

    private static void RewriteWithDescriptorHandler(MigrationRewriteContext context)
    {
        var temporaryBodyPath = context.TargetPath + ".body.tmp";
        try
        {
            using (var source = new IndexInput(context.SourcePath))
            using (var frame = CodecFileReader.OpenSupported(source, context.Descriptor))
            using (var body = new IndexInput(context.SourcePath, frame.BodyStart, frame.BodyLength))
            using (var targetBody = new IndexOutput(temporaryBodyPath, durable: true))
            {
                context.Descriptor.MigrationHandler!.Migrate(body, targetBody);
            }

            CodecFileWriter.WriteAtomically(context.TargetPath, context.Descriptor, durable: true, target =>
            {
                using var body = new IndexInput(temporaryBodyPath);
                long remaining = body.Length;
                while (remaining > 0)
                {
                    int count = (int)Math.Min(64 * 1024, remaining);
                    target.WriteBytes(body.BorrowSpan(count));
                    remaining -= count;
                }
            });
        }
        finally
        {
            TryDeleteTemporaryFile(temporaryBodyPath);
        }
    }

    private static void RewriteWithFamilyCoordinator(
        MigrationRewriteContext context,
        CodecFamilyDescriptor family)
    {
        var sourceBodies = new Dictionary<string, IndexInput>(StringComparer.Ordinal);
        var targetBodies = new Dictionary<string, IndexOutput>(StringComparer.Ordinal);
        var targetFiles = new Dictionary<string, (string Path, string BodyPath, CodecFileDescriptor Descriptor)>(StringComparer.Ordinal);
        try
        {
            foreach (var sourceFileName in context.Action.SourcePaths)
            {
                if (!context.Catalog.TryMatchFile(sourceFileName, out var descriptor) ||
                    descriptor is null ||
                    descriptor.FamilyId != family.FamilyId)
                {
                    throw new InvalidDataException(
                        $"Coordinated migration for family '{family.FamilyId}' cannot resolve source file '{sourceFileName}'.");
                }

                var sourcePath = Path.Combine(context.TargetDirectory, sourceFileName);
                using var source = new IndexInput(sourcePath);
                using var frame = CodecFileReader.OpenSupported(source, descriptor);
                if (!sourceBodies.TryAdd(descriptor.FormatId, frame.OpenBodyInput()))
                {
                    throw new InvalidDataException(
                        $"Coordinated migration family '{family.FamilyId}' has multiple files for format '{descriptor.FormatId}'.");
                }

                var targetFileName = GetTargetFileName(sourceFileName, context.Action.SegmentId, context.SegmentIdMap);
                var targetPath = Path.Combine(context.TargetDirectory, targetFileName);
                var bodyPath = targetPath + ".family-body.tmp";
                targetFiles.Add(descriptor.FormatId, (targetPath, bodyPath, descriptor));
                targetBodies.Add(descriptor.FormatId, new IndexOutput(bodyPath, durable: true));
            }

            family.MigrationCoordinator!.Migrate(sourceBodies, targetBodies);
            foreach (var output in targetBodies.Values)
                output.Dispose();
            targetBodies.Clear();

            foreach (var target in targetFiles.Values)
            {
                CodecFileWriter.WriteAtomically(target.Path, target.Descriptor, durable: true, output =>
                {
                    using var body = new IndexInput(target.BodyPath);
                    long remaining = body.Length;
                    while (remaining > 0)
                    {
                        int count = (int)Math.Min(64 * 1024, remaining);
                        output.WriteBytes(body.BorrowSpan(count));
                        remaining -= count;
                    }
                });
                context.RewrittenTargetPaths.Add(target.Path);
            }
        }
        finally
        {
            foreach (var input in sourceBodies.Values)
                input.Dispose();
            foreach (var output in targetBodies.Values)
                output.Dispose();
            foreach (var target in targetFiles.Values)
                TryDeleteTemporaryFile(target.BodyPath);
        }
    }

    private static bool PathsEqual(string left, string right)
        => string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private sealed record PostingRow(int DocId, int Frequency, int[] Positions, byte[][] Payloads);

    private sealed record MigrationRewriteContext(
        string TargetDirectory,
        string SourcePath,
        string TargetPath,
        IndexCodecMigrationAction Action,
        CodecFileDescriptor Descriptor,
        CodecCatalog Catalog,
        IReadOnlyDictionary<string, string> SegmentIdMap,
        HashSet<string> RewrittenTargetPaths);
}
