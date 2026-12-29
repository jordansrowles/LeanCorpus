using System.Buffers;
using System.Runtime.CompilerServices;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>Serialises tests that temporarily change the process current directory.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MMapDirectoryCurrentDirectoryCollection
{
    public const string Name = "MMapDirectory current directory";
}

/// <summary>
/// Contains unit tests for MMap Directory.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Collection(MMapDirectoryCurrentDirectoryCollection.Name)]
public sealed class MMapDirectoryTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public MMapDirectoryTests(TestDirectoryFixture fixture) => _fixture = fixture;

    /// <summary>
    /// Verifies the MMap Directory: Open Input Returns Readable Span scenario.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Open Input Returns Readable Span")]
    public void MMapDirectory_OpenInput_ReturnsReadableSpan()
    {
        // Write known bytes to a file, open via MMapDirectory,
        // assert the returned IndexInput span contains the exact bytes.
        var dir = new MMapDirectory(_fixture.Path);
        var fileName = "test_readable.bin";
        var expected = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04 };

        using (var output = dir.CreateOutput(fileName))
        {
            output.WriteBytes(expected);
        }

        using var input = dir.OpenInput(fileName);
        Assert.Equal(expected, input.ReadSpan(expected.Length).ToArray());
        input.Seek(0);
        Assert.Equal(expected, input.ReadBytes(expected.Length));
    }

    /// <summary>
    /// Verifies the Index Input: Read Unaligned Returns Correct Primitive scenario.
    /// </summary>
    [Fact(DisplayName = "Index Input: Read Unaligned Returns Correct Primitive")]
    public void IndexInput_ReadUnaligned_ReturnsCorrectPrimitive()
    {
        // Write a float and an int at non-aligned offsets, read back via
        // Unsafe.ReadUnaligned<T>, assert values match.
        var dir = new MMapDirectory(_fixture.Path);
        var fileName = "test_unaligned.bin";
        float expectedFloat = 3.14f;
        int expectedInt = 42;

        using (var output = dir.CreateOutput(fileName))
        {
            output.WriteByte(0xFF); // padding byte to create misalignment
            output.WriteInt32(expectedInt);
            output.WriteSingle(expectedFloat);
        }

        using var input = dir.OpenInput(fileName);
        input.Seek(1); // skip padding
        var actualInt = input.ReadInt32();
        var actualFloat = input.ReadSingle();

        Assert.Equal(expectedInt, actualInt);
        Assert.Equal(expectedFloat, actualFloat);
    }

    /// <summary>
    /// Verifies the Index Output: Write And Flush Produces Durable File scenario.
    /// </summary>
    [Fact(DisplayName = "Index Output: Dispose Leaves Every Byte In The File")]
    public void IndexOutput_Dispose_LeavesEveryByteInTheFile()
    {
        var dir = new MMapDirectory(_fixture.Path);
        var fileName = "test_durable.bin";
        var expected = new byte[256];
        for (int i = 0; i < expected.Length; i++)
            expected[i] = (byte)(i & 0xFF);

        using (var output = dir.CreateOutput(fileName))
        {
            output.WriteBytes(expected);
        }

        var filePath = System.IO.Path.Combine(_fixture.Path, fileName);
        var actual = File.ReadAllBytes(filePath);
        Assert.Equal(expected, actual);
    }

    [Fact(DisplayName = "Index Output: A Preallocated File Holds Only What Was Written")]
    public void IndexOutput_Preallocated_HoldsOnlyWhatWasWritten()
    {
        string filePath = Path.Combine(_fixture.Path, "test_preallocation.bin");
        using (var output = new IndexOutput(filePath, preallocationSize: 1024 * 1024))
            output.WriteBytes([1, 2, 3, 4]);

        Assert.Equal(4, new FileInfo(filePath).Length);
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(filePath));
    }

    [Fact(DisplayName = "Index Output: Stale Write After Dispose Throws")]
    public void IndexOutput_WriteAfterDispose_ThrowsWithoutMutatingRentedBuffer()
    {
        string filePath = Path.Combine(_fixture.Path, "disposed-output.bin");
        var output = new IndexOutput(filePath);
        output.Dispose();

        // Rent enough buffers that the one the output gave back is among them.
        byte[][] rented = Enumerable.Range(0, 64).Select(static _ => ArrayPool<byte>.Shared.Rent(65536)).ToArray();
        try
        {
            foreach (byte[] buffer in rented)
                Array.Fill(buffer, (byte)0x5A);

            Assert.Throws<ObjectDisposedException>(() => output.WriteByte(0xFF));
            Assert.All(rented, static buffer => Assert.Equal((byte)0x5A, buffer[0]));
        }
        finally
        {
            foreach (byte[] buffer in rented)
                ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Verifies the Index Input: Read Int 32 Beyond File End Throws End Of Stream Exception scenario.
    /// </summary>
    [Fact(DisplayName = "Index Input: Read Int 32 Beyond File End Throws End Of Stream Exception")]
    public void IndexInput_ReadInt32_BeyondFileEnd_ThrowsEndOfStreamException()
    {
        var dir = new MMapDirectory(_fixture.Path);
        var fileName = "test_bounds.bin";

        using (var output = dir.CreateOutput(fileName))
        {
            output.WriteByte(0xAA);
        }

        using var input = dir.OpenInput(fileName);
        Assert.Throws<EndOfStreamException>(() => input.ReadInt32());
    }

    /// <summary>
    /// Verifies the MMap Directory: Path Traversal File Name Throws Argument Exception scenario.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Path Traversal File Name Throws Argument Exception")]
    public void MMapDirectory_PathTraversalFileName_ThrowsArgumentException()
    {
        var dir = new MMapDirectory(_fixture.Path);
        Assert.Throws<ArgumentException>(() => dir.OpenInput("..\\..\\windows\\win.ini"));
    }

    /// <summary>
    /// Verifies the MMap Directory: Null Path Throws scenario.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Null Path Throws Argument Null Exception")]
    public void MMapDirectory_NullPath_Throws()
        => Assert.Throws<ArgumentNullException>(() => new MMapDirectory(null!));

    /// <summary>
    /// Verifies the MMap Directory: Creates Missing Directory scenario.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Creates Missing Directory")]
    public void MMapDirectory_CreatesMissingDirectory()
    {
        var path = Path.Combine(_fixture.Path, "newdir_" + Guid.NewGuid().ToString("N")[..6]);
        Assert.False(Directory.Exists(path));
        using var _ = new MMapDirectory(path);
        Assert.True(Directory.Exists(path));
    }

    [Fact(DisplayName = "MMap Directory: Relative Path Retains Its Construction Directory")]
    public void MMapDirectory_RelativePath_RetainsConstructionDirectory()
    {
        var originalCurrentDirectory = Environment.CurrentDirectory;
        var root = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("tests"), "LeanCorpus_Tests", Guid.NewGuid().ToString("N"));
        var constructionDirectory = Path.Combine(root, "construction");
        var changedDirectory = Path.Combine(root, "changed");
        Directory.CreateDirectory(constructionDirectory);
        Directory.CreateDirectory(changedDirectory);

        try
        {
            Environment.CurrentDirectory = constructionDirectory;
            using var directory = new MMapDirectory("index");
            var expectedDirectoryPath = Path.Combine(constructionDirectory, "index");

            Assert.Equal(expectedDirectoryPath, directory.DirectoryPath);

            Environment.CurrentDirectory = changedDirectory;
            using (var output = directory.CreateOutput("written-after-change.bin"))
                output.WriteByte(1);

            Assert.True(File.Exists(Path.Combine(expectedDirectoryPath, "written-after-change.bin")));
            Assert.False(File.Exists(Path.Combine(changedDirectory, "index", "written-after-change.bin")));
        }
        finally
        {
            Environment.CurrentDirectory = originalCurrentDirectory;
            TestDirectoryFixture.TryDeleteDirectory(root);
        }
    }

    /// <summary>
    /// Verifies that null file name throws in FileExists.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Null File Name Throws Argument Null Exception")]
    public void MMapDirectory_NullFileName_Throws()
    {
        var dir = new MMapDirectory(_fixture.Path);
        Assert.Throws<ArgumentNullException>(() => dir.FileExists(null!));
    }

    /// <summary>
    /// Verifies that empty file name throws in FileExists.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Empty File Name Throws Argument Exception")]
    public void MMapDirectory_EmptyFileName_Throws()
    {
        var dir = new MMapDirectory(_fixture.Path);
        Assert.Throws<ArgumentException>(() => dir.FileExists(string.Empty));
    }

    /// <summary>
    /// Verifies that a whitespace file name throws in FileExists.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Whitespace File Name Throws Argument Exception")]
    public void MMapDirectory_WhitespaceFileName_Throws()
    {
        var dir = new MMapDirectory(_fixture.Path);
        Assert.Throws<ArgumentException>(() => dir.FileExists("   "));
    }

    /// <summary>
    /// Verifies that a forward-slash in a file name throws.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Forward Slash In Name Throws Argument Exception")]
    public void MMapDirectory_ForwardSlash_Throws()
    {
        var dir = new MMapDirectory(_fixture.Path);
        Assert.Throws<ArgumentException>(() => dir.FileExists("sub/file.txt"));
    }

    /// <summary>
    /// Verifies that a control character in a file name throws.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Control Char In Name Throws Argument Exception")]
    public void MMapDirectory_ControlChar_Throws()
    {
        var dir = new MMapDirectory(_fixture.Path);
        Assert.Throws<ArgumentException>(() => dir.FileExists("file\x01.txt"));
    }

    /// <summary>
    /// Verifies that a colon in a file name throws (prevents ADS on Windows).
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Colon In Name Throws Argument Exception")]
    public void MMapDirectory_ColonInName_Throws()
    {
        var dir = new MMapDirectory(_fixture.Path);
        Assert.Throws<ArgumentException>(() => dir.FileExists("file:stream.txt"));
    }

    /// <summary>
    /// Verifies FileExists returns true for an existing file.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: FileExists Tells A File From A Missing One")]
    public void MMapDirectory_FileExists_TellsAFileFromAMissingOne()
    {
        var dir = new MMapDirectory(_fixture.Path);
        var name = "present_" + Guid.NewGuid().ToString("N")[..6] + ".bin";
        Assert.False(dir.FileExists(name));

        File.WriteAllText(Path.Combine(_fixture.Path, name), "x");
        Assert.True(dir.FileExists(name));
    }

    /// <summary>
    /// Verifies ListAll returns only file names without directory path.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: ListAll Returns File Names Without Path")]
    public void MMapDirectory_ListAll_ReturnsFileNamesOnly()
    {
        var sub = Path.Combine(_fixture.Path, "listall_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        var dir = new MMapDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "a.seg"), "x");
        File.WriteAllText(Path.Combine(sub, "b.seg"), "y");

        var files = dir.ListAll();
        Assert.Contains("a.seg", files);
        Assert.Contains("b.seg", files);
        Assert.All(files, f => Assert.Equal(f, Path.GetFileName(f)));
    }

    /// <summary>
    /// Verifies DeleteFile removes the named file from the directory.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: DeleteFile Removes The File")]
    public void MMapDirectory_DeleteFile_RemovesFile()
    {
        var sub = Path.Combine(_fixture.Path, "del_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        var dir = new MMapDirectory(sub);
        var name = "del_me.bin";
        File.WriteAllText(Path.Combine(sub, name), "bye");

        dir.DeleteFile(name);
        Assert.False(File.Exists(Path.Combine(sub, name)));
    }

    [Fact(DisplayName = "MMap Directory: Separate Instances Share Deferred Deletion")]
    public void MMapDirectory_SeparateInstances_ShareDeferredDeletion()
    {
        var sub = Path.Combine(_fixture.Path, "shared_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        var filePath = Path.Combine(sub, "shared.bin");
        File.WriteAllBytes(filePath, [1, 2, 3]);
        using var readerDirectory = new MMapDirectory(sub);
        using var writerDirectory = new MMapDirectory(sub);

        var input = readerDirectory.OpenInput("shared.bin");
        writerDirectory.DeleteFile("shared.bin");
        Assert.True(File.Exists(filePath));

        input.Dispose();
        Assert.False(File.Exists(filePath));
    }

    [Fact(DisplayName = "MMap Directory: Snapshot Defers Deletion Until Final Release")]
    public void MMapDirectory_Snapshot_DefersDeletionUntilFinalRelease()
    {
        var sub = Path.Combine(_fixture.Path, "snapshot_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        var filePath = Path.Combine(sub, "segment.pos");
        File.WriteAllBytes(filePath, [1]);
        using var first = new MMapDirectory(sub);
        using var second = new MMapDirectory(sub);

        // A snapshot alone keeps the file.
        var alone = first.AcquireSnapshot(["segment.pos"]);
        second.DeleteFile("segment.pos");
        Assert.True(File.Exists(filePath));
        alone.Dispose();
        Assert.False(File.Exists(filePath));

        // With an open input beside it, the last of the two decides.
        File.WriteAllBytes(filePath, [1]);
        var snapshot = first.AcquireSnapshot(["segment.pos"]);
        var input = second.OpenInput("segment.pos");
        second.DeleteFile("segment.pos");
        snapshot.Dispose();
        Assert.True(File.Exists(filePath));

        input.Dispose();
        Assert.False(File.Exists(filePath));
    }

    [Fact(DisplayName = "MMap Directory: Finalised Input Releases Deferred Deletion Lease")]
    public void MMapDirectory_FinalisedInput_ReleasesDeferredDeletionLease()
    {
        var sub = Path.Combine(_fixture.Path, "finalised_input_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        const string fileName = "abandoned.bin";
        var filePath = Path.Combine(sub, fileName);
        File.WriteAllBytes(filePath, [1]);
        using var readerDirectory = new MMapDirectory(sub);
        using var writerDirectory = new MMapDirectory(sub);

        var abandonedInput = OpenAbandonedInput(readerDirectory, fileName);
        writerDirectory.DeleteFile(fileName);
        Assert.True(File.Exists(filePath));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(abandonedInput.IsAlive);
        Assert.True(SpinWait.SpinUntil(
            () => !File.Exists(filePath),
            TimeSpan.FromSeconds(5)),
            "The finalised input did not release its deferred-deletion lease.");
    }

    [Fact(DisplayName = "MMap Directory: Copied File Lease Releases Only Once")]
    public void FileLease_CopiedLease_ReleasesOnlyOnce()
    {
        var sub = Path.Combine(_fixture.Path, "file_lease_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        const string fileName = "shared.bin";
        var filePath = Path.Combine(sub, fileName);
        File.WriteAllBytes(filePath, [1]);

        var state = FileLifetimeRegistry.ForDirectory(sub);
        var first = state.Acquire(fileName);
        var second = state.Acquire(fileName);
        var firstCopy = first;
        state.Delete(fileName);

        firstCopy.Dispose();
        first.Dispose();

        Assert.True(File.Exists(filePath));

        second.Dispose();
        Assert.False(File.Exists(filePath));
    }

    [Fact(DisplayName = "MMap Directory: Failed Snapshot Acquisition Releases No Files")]
    public void MMapDirectory_FailedSnapshot_ReleasesNoFiles()
    {
        var sub = Path.Combine(_fixture.Path, "failed_snapshot_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        var filePath = Path.Combine(sub, "present.bin");
        File.WriteAllBytes(filePath, [1]);
        using var directory = new MMapDirectory(sub);

        Assert.Throws<FileNotFoundException>(() =>
            directory.AcquireSnapshot(["present.bin", "missing.bin"]));
        Assert.True(File.Exists(filePath));

        // Nothing holds it either.
        directory.DeleteFile("present.bin");
        Assert.False(File.Exists(filePath));
    }

    [Fact(DisplayName = "MMap Directory: Concurrent Acquire Delete Race Does Not Lose Deferred Delete")]
    public async Task MMapDirectory_ConcurrentAcquireDelete_DoesNotLoseDeferredDelete()
    {
        var sub = Path.Combine(_fixture.Path, "race_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        using var first = new MMapDirectory(sub);
        using var second = new MMapDirectory(sub);

        for (int i = 0; i < 50; i++)
        {
            string name = $"race-{i}.bin";
            string path = Path.Combine(sub, name);
            File.WriteAllBytes(path, [1]);
            using var gate = new ManualResetEventSlim();
            FileSnapshotLease? lease = null;
            var acquire = Task.Run(() =>
            {
                gate.Wait();
                try { lease = first.AcquireSnapshot([name]); }
                catch (FileNotFoundException) { }
            }, TestContext.Current.CancellationToken);
            var delete = Task.Run(() =>
            {
                gate.Wait();
                second.DeleteFile(name);
            }, TestContext.Current.CancellationToken);
            gate.Set();
            await Task.WhenAll(acquire, delete);
            // The snapshot either came first and keeps the file, or found it gone.
            Assert.Equal(lease is not null, File.Exists(path));
            lease?.Dispose();
            Assert.False(File.Exists(path));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenAbandonedInput(MMapDirectory directory, string fileName)
        => new(directory.OpenInput(fileName));

    /// <summary>
    /// Verifies that Dispose closes tracked IndexInput instances.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: Dispose Closes Tracked Inputs")]
    public void MMapDirectory_Dispose_ClosesTrackedInputs()
    {
        var sub = Path.Combine(_fixture.Path, "disp_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        var filePath = Path.Combine(sub, "tracked.bin");
        File.WriteAllBytes(filePath, [1, 2, 3]);

        var mmap = new MMapDirectory(sub);
        var input = mmap.OpenInput("tracked.bin");
        if (OperatingSystem.IsLinux())
            Assert.Contains(filePath, File.ReadAllText("/proc/self/maps"), StringComparison.Ordinal);
        mmap.Dispose();
        if (OperatingSystem.IsLinux())
            Assert.DoesNotContain(filePath, File.ReadAllText("/proc/self/maps"), StringComparison.Ordinal);

        var disposedField = typeof(IndexInput).GetField("_disposed",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(disposedField);
        Assert.True((bool)disposedField.GetValue(input)!);
        Assert.Throws<ObjectDisposedException>(() => input.ReadByte());
    }

    /// <summary>
    /// Verifies that CreateOutput after Dispose throws ObjectDisposedException.
    /// </summary>
    [Fact(DisplayName = "MMap Directory: CreateOutput After Dispose Throws ObjectDisposed")]
    public void MMapDirectory_CreateOutput_AfterDispose_Throws()
    {
        var sub = Path.Combine(_fixture.Path, "disp2_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(sub);
        var mmap = new MMapDirectory(sub);
        mmap.Dispose();
        Assert.Throws<ObjectDisposedException>(() => mmap.CreateOutput("file.dat"));
    }

    /// <summary>
    /// Verifies the Index Output: Use Pooled Buffer No Heap Allocation scenario.
    /// </summary>
    [Fact(DisplayName = "Index Output: Use Pooled Buffer No Heap Allocation")]
    public void IndexOutput_UsePooledBuffer_NoHeapAllocation()
    {
        // Write 10 MB through IndexOutput, assert GC allocation delta
        // is below a defined threshold.
        var dir = new MMapDirectory(_fixture.Path);
        var fileName = "test_pooled.bin";
        var data = new byte[1024];
        Array.Fill<byte>(data, 0xAB);

        // Warm up
        using (var warmup = dir.CreateOutput("warmup.bin"))
        {
            warmup.WriteBytes(data);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();

        using (var output = dir.CreateOutput(fileName))
        {
            for (int i = 0; i < 10_240; i++)
                output.WriteBytes(data);
        }

        long after = GC.GetAllocatedBytesForCurrentThread();
        long allocated = after - before;

        byte[] written = File.ReadAllBytes(Path.Combine(_fixture.Path, fileName));
        Assert.Equal(10_240 * data.Length, written.Length);
        Assert.Equal(-1, written.AsSpan().IndexOfAnyExcept((byte)0xAB));
        Assert.True(allocated < 100_000,
            $"Expected fewer than 100 KB allocated, but got {allocated / 1024.0:F1} KB");
    }
}
