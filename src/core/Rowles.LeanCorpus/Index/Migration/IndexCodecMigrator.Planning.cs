using Rowles.LeanCorpus.Codecs.CodecKit;
using System.Diagnostics;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Index.Format;
using Rowles.LeanCorpus.Store;
using System.Text.Json;

namespace Rowles.LeanCorpus.Index.Migration;

public static partial class IndexCodecMigrator
{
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

        ValidateVectorActions(inventory.DirectoryPath, actions);

        return new IndexCodecMigrationPlan
        {
            Inventory = inventory,
            Actions = actions,
            CanExecute = actions.All(static action => action.CanExecute) && lifecycleIssues.Count == 0,
            Issues = inventory.Issues.Concat(lifecycleIssues).ToArray()
        };
    }

    private static void ValidateVectorActions(string directoryPath, List<IndexCodecMigrationAction> actions)
    {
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
                using var directory = new MMapDirectory(directoryPath);
                using ISegmentFileSource files = action.CompoundFileName is null
                    ? new LooseSegmentFileSource(directory, action.SegmentId ?? throw new InvalidDataException("Vector migration requires owning segment metadata."))
                    : new CompoundSegmentFileSource(directory, action.SegmentId!);
                if (requiresLegacyPresenceReconstruction)
                    _ = ReconstructVectorPresence(directoryPath, action, files.OpenInput);
                else
                    ValidateQuantisedVectorV2(directoryPath, action, files.OpenInput);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or OverflowException or InvalidOperationException or JsonException)
            {
                actions[i] = action with { CanExecute = false, ReasonCannotExecute = exception.Message };
            }
        }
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

            actions.Add(CreateMigrationAction(file, actionFiles, descriptor, behaviour, catalog));
        }
    }

    private static IndexCodecMigrationAction CreateMigrationAction(
        CodecFileInventory file,
        CodecFileInventory[] actionFiles,
        CodecFileDescriptor descriptor,
        CodecMigrationBehaviour behaviour,
        CodecCatalog catalog)
    {
        bool hasFamilyCoordinator = catalog.TryGetFamily(descriptor.FamilyId, out var family) &&
                                    family?.MigrationCoordinator is not null;
        bool canExecute = behaviour is not CodecMigrationBehaviour.Unsupported
            && (behaviour == CodecMigrationBehaviour.Reframe ||
                descriptor.MigrationHandler is not null ||
                (behaviour == CodecMigrationBehaviour.CoordinatedRewrite && hasFamilyCoordinator) ||
                BuiltInMigrationWriters.ContainsKey(descriptor.FormatId));
        string subject = behaviour == CodecMigrationBehaviour.CoordinatedRewrite
            ? $"{descriptor.FamilyId} files for segment '{file.SegmentId}'"
            : file.FileName;
        return new IndexCodecMigrationAction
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
        };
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
}
