using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Execution;

public sealed partial class LocalIndexHandle
{
    #region Commits and snapshots

    /// <summary>Commits pending writes when this handle is writable.</summary>
    public async ValueTask<CommitResult> CommitAsync(bool refresh = false, CancellationToken cancellationToken = default)
    {
        ThrowIfClosing();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfClosing();
            return await _runtime.Commits.CommitAsync(refresh, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Waits until the requested local sequence is durable.</summary>
    public ValueTask<LocalCommitReceipt> WaitUntilCommittedAsync(long sequenceNumber, CancellationToken cancellationToken = default) =>
        _runtime.Commits.WaitUntilCommittedAsync(sequenceNumber, cancellationToken);

    /// <summary>Refreshes the local readable generation.</summary>
    public async ValueTask RefreshAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfClosing();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfClosing();
            _runtime.Refresh();
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Acquires a lease that pins one committed generation and its files.</summary>
    public async ValueTask<CommitSnapshotLease> AcquireCommitSnapshotAsync(CancellationToken cancellationToken = default)
    {
        using var operation = await EnterOperationAsync(cancellationToken).ConfigureAwait(false);
        if (Mode != LocalIndexOpenMode.ReadWrite)
            throw new InvalidOperationException("A read-only local copy cannot create a writer snapshot.");
        IndexRuntime runtime = _runtime;
        IDisposable pin = runtime.EnterPhysicalOperation();
        IndexSnapshot? snapshot = null;
        try
        {
            snapshot = runtime.Writer.CreateSnapshot();
            IndexBackupManifest manifest = runtime.Writer.CreateBackupManifest(snapshot);
            var lease = new RuntimeCommitSnapshotLease(runtime, snapshot, manifest, Descriptor.SchemaHash, pin, this);
            Interlocked.Increment(ref _activeSnapshots);
            return lease;
        }
        catch
        {
            try { if (snapshot is not null) runtime.Writer.ReleaseSnapshot(snapshot); }
            finally { pin.Dispose(); }
            throw;
        }
    }

    /// <summary>Atomically installs a pinned commit into this read-only local copy.</summary>
    public async ValueTask<CommitInstallResult> InstallCommitAsync(CommitSnapshotLease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ThrowIfClosing();
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _transition.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _operationGate.Release();
            throw;
        }
        try
        {
            ThrowIfClosing();
            if (CheckInstall(lease) is { } result)
                return result;

            string installRoot = Path.GetDirectoryName(_path)!;
            string staging = Path.Combine(installRoot, $".install-{Descriptor.Id.Value}-{Guid.NewGuid():N}-backup");
            string materialised = Path.Combine(installRoot, $".install-{Descriptor.Id.Value}-{Guid.NewGuid():N}-candidate");
            string previous = Path.Combine(Path.GetDirectoryName(_path)!, $".previous-{Descriptor.Id.Value}-{Guid.NewGuid():N}");
            IndexRuntime oldRuntime = _runtime;
            IndexRuntime? candidateRuntime = null;
            bool publicationStarted = false;
            bool oldRootMoved = false;
            bool preserveInstallArtifacts = false;
            Interlocked.Exchange(ref _installing, 1);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                _installOperations.Materialise(lease, staging, materialised, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                // No cancellation checks occur after this point. The directory
                // publication sequence must either finish or execute rollback.
                publicationStarted = true;
                _runtime = oldRuntime;
                ReleaseHeldSnapshots();
                await oldRuntime.DisposeAsync().ConfigureAwait(false);
                _installOperations.MoveDirectory(_path, previous);
                oldRootMoved = true;
                _installOperations.MoveDirectory(materialised, _path);
                candidateRuntime = await CreateRuntimeAsync(LocalIndexOpenMode.ReadOnly, CancellationToken.None).ConfigureAwait(false);
                _runtime = candidateRuntime;
                candidateRuntime = null;
                Volatile.Write(ref _lastInstallError, null);
                TryDeleteDirectory(previous);
                return new CommitInstalled(new LocalCommitReceipt(0, 0, lease.CommitGeneration, lease.ContentToken, true, true));
            }
            catch (OperationCanceledException) when (!publicationStarted)
            {
                throw;
            }
            catch (Exception exception)
            {
                Volatile.Write(ref _lastInstallError, exception.Message);
                if (!publicationStarted)
                {
                    _runtime.MarkDegraded();
                    return new CommitRejected(exception.Message);
                }

                Exception? rollbackFailure = await TryRollbackInstallAsync(oldRuntime, previous, oldRootMoved, candidateRuntime).ConfigureAwait(false);
                if (rollbackFailure is not null)
                {
                    preserveInstallArtifacts = true;
                    MarkUnusable(exception, rollbackFailure);
                    return new CommitRejected($"Commit installation failed and the local index is unusable: {exception.Message}");
                }

                return new CommitRejected(exception.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _installing, 0);
                TryDeleteDirectory(staging);
                if (!preserveInstallArtifacts)
                {
                    TryDeleteDirectory(materialised);
                    TryDeleteDirectory(previous);
                }
            }
        }
        finally
        {
            _transition.Release();
            _operationGate.Release();
        }
    }

    private CommitInstallResult? CheckInstall(CommitSnapshotLease lease)
    {
        if (!IsUsable)
            return new CommitRejected("The local index is unusable after a previous installation failure.");
        if (Mode != LocalIndexOpenMode.ReadOnly)
            return new CommitRejected("A commit cannot be installed into an active writable local copy.");
        if (lease is not RuntimeCommitSnapshotLease source)
            return new CommitRejected("The snapshot lease was not created by this Community local store.");
        if (!string.Equals(source.SchemaHash, Descriptor.SchemaHash, StringComparison.Ordinal))
            return new CommitRejected("The commit snapshot schema does not match this local physical index.");
        using (var current = _runtime.Searchers.AcquireLease())
        {
            if (lease.CommitGeneration < current.CommitGeneration)
                return new CommitRejected($"The commit generation {lease.CommitGeneration} is older than the visible target generation {current.CommitGeneration}.");
            if (current.CommitGeneration == lease.CommitGeneration)
                return current.ContentToken == lease.ContentToken
                    ? new CommitAlreadyPresent(lease.CommitGeneration)
                    : new CommitRejected("The target already contains a different commit with the same generation.");
        }
        return null;
    }

    /// <summary>Restores the previous root and reopens it; returns the failure, or <see langword="null"/> when rollback succeeded.</summary>
    private async ValueTask<Exception?> TryRollbackInstallAsync(
        IndexRuntime oldRuntime,
        string previous,
        bool oldRootMoved,
        IndexRuntime? candidateRuntime)
    {
        try
        {
            if (candidateRuntime is not null)
                await candidateRuntime.DisposeAsync().ConfigureAwait(false);

            if (oldRootMoved)
            {
                if (Directory.Exists(_path) && Directory.Exists(previous))
                {
                    string failed = Path.Combine(Path.GetDirectoryName(_path)!, $".failed-{Descriptor.Id.Value}-{Guid.NewGuid():N}");
                    _installOperations.MoveDirectory(_path, failed);
                    _installOperations.MoveDirectory(previous, _path);
                    TryDeleteDirectory(failed);
                }
                else if (!Directory.Exists(_path) && Directory.Exists(previous))
                {
                    _installOperations.MoveDirectory(previous, _path);
                }
                else if (!Directory.Exists(_path))
                {
                    throw new IOException("The previous local index root is missing and could not be restored.");
                }
            }

            // Reopening the old root is part of rollback. A directory that is
            // present but cannot be reopened is not a healthy readable copy.
            _runtime = await CreateRuntimeAsync(LocalIndexOpenMode.ReadOnly, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception)
        {
            try { oldRuntime.MarkDegraded(); } catch { /* the runtime may already be disposed */ }
            return exception;
        }
    }

    private void MarkUnusable(Exception installFailure, Exception rollbackFailure)
    {
        Volatile.Write(ref _lastInstallError, $"{installFailure.Message} Rollback failed: {rollbackFailure.Message}");
        Interlocked.Exchange(ref _unusable, 1);
        _runtime.MarkDegraded();
    }

    private sealed class RuntimeCommitSnapshotLease(IndexRuntime runtime, IndexSnapshot snapshot, IndexBackupManifest manifest, string schemaHash, IDisposable physicalPin, LocalIndexHandle owner) : CommitSnapshotLease, ICommitSnapshotSource
    {
        private readonly Lock _lifetimeGate = new();
        private bool _disposeRequested;
        private int _activeUses;
        private int _released;
        internal string SchemaHash => schemaHash;
        public override long CommitGeneration => manifest.CommitGeneration;
        public override long ContentToken => manifest.ContentToken;
        public override IndexBackupManifest Manifest => manifest;

        public override Stream OpenRead(string fileName)
        {
            AcquireUse();
            try
            {
                if (manifest.Files.All(file => !string.Equals(file.FileName, fileName, StringComparison.Ordinal)))
                    throw new ArgumentException("The file is not part of this commit snapshot.", nameof(fileName));
                return new SnapshotReadStream(Path.Combine(runtime.Path, fileName), this);
            }
            catch { ReleaseUse(); throw; }
        }

        public void CreateBackup(string path, CancellationToken cancellationToken)
        {
            AcquireUse();
            try { runtime.Writer.BackupSnapshot(snapshot, path, new IndexBackupOptions { OverwriteBackupDirectory = true }, cancellationToken); }
            finally { ReleaseUse(); }
        }

        private void AcquireUse()
        {
            lock (_lifetimeGate)
            {
                ObjectDisposedException.ThrowIf(_disposeRequested, this);
                _activeUses++;
            }
        }

        private void ReleaseUse()
        {
            bool release;
            lock (_lifetimeGate) release = --_activeUses == 0 && _disposeRequested;
            if (release) ReleaseSnapshot();
        }

        public override void Dispose()
        {
            bool release;
            lock (_lifetimeGate)
            {
                if (_disposeRequested) return;
                _disposeRequested = true;
                release = _activeUses == 0;
            }
            if (release) ReleaseSnapshot();
        }

        private void ReleaseSnapshot()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            try { runtime.Writer.ReleaseSnapshot(snapshot); }
            finally
            {
                Interlocked.Decrement(ref owner._activeSnapshots);
                physicalPin.Dispose();
            }
        }

        private sealed class SnapshotReadStream(string path, RuntimeCommitSnapshotLease owner) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)
        {
            private int _released;
            protected override void Dispose(bool disposing)
            {
                try { base.Dispose(disposing); }
                finally { if (disposing) Release(); }
            }
            public override async ValueTask DisposeAsync()
            {
                try { await base.DisposeAsync().ConfigureAwait(false); }
                finally { Release(); }
            }
            private void Release()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0) owner.ReleaseUse();
            }
        }
    }

    #endregion
}
