using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text;

using Rowles.NativeABI.Runtime;

namespace Rowles.NativeABI.Tests;

public sealed class RuntimeTests
{
    [Fact]
    public void AsyncReleaseWaitsForLastCall()
    {
        var resource = new AsyncResource();
        var handle = NativeHandles.Add(resource, true);
        int mark = NativeHandles.Mark();
        NativeHandles.Get<AsyncResource>(handle, "item");
        NativeCommon.Free(handle);
        Assert.Equal(0, resource.Releases);
        NativeHandles.Unpin(mark);
        Assert.Equal(1, resource.Releases);
    }

    [Fact]
    public void StaleAndWrongHandlesFail()
    {
        var handle = NativeHandles.Add("old", false);
        Assert.Throws<NativeHandleException>(() => NativeHandles.Get<int>(handle, "item"));
        NativeCommon.Free(handle);
        var next = NativeHandles.Add("new", false);
        Assert.Throws<NativeHandleException>(() => NativeCommon.Free(handle));
        Assert.Throws<NativeHandleException>(() => NativeHandles.Get<string>(handle, "item"));
        NativeCommon.Free(next);
    }

    [Fact]
    public void FreeWaitsForLastNestedUseToDispose()
    {
        var item = new TrackedResource();
        var handle = NativeHandles.Add(item, true);
        int start = NativeHandles.Mark();
        NativeHandles.Get<TrackedResource>(handle, "item");
        int nested = NativeHandles.Mark();
        NativeHandles.Get<TrackedResource>(handle, "item");
        var thread = new Thread(() => NativeCommon.Free(handle));
        thread.Start();
        thread.Join();
        Assert.Null(NativeHandles.Peek(handle));
        NativeHandles.Unpin(nested);
        Assert.Equal(0, item.Releases);
        NativeHandles.Unpin(start);
        Assert.Equal(1, item.Releases);
    }

    [Fact]
    public void ExhaustionNeverReusesHandlesAndReleasesOnlyOwnedResults()
    {
        var counter = typeof(NativeHandles).GetField("_last", BindingFlags.Static | BindingFlags.NonPublic)!;
        var saved = counter.GetValue(null);
        var item = new TrackedResource();
        try
        {
            counter.SetValue(null, long.MaxValue);
            Assert.Throws<OverflowException>(() => NativeHandles.Add(item, true));
            Assert.Throws<OverflowException>(() => NativeHandles.Add(item, false));
            Assert.Equal(1, item.Releases);
        }
        finally { counter.SetValue(null, saved); }
    }

    [Fact]
    [SuppressMessage("Security", "S6640:Unsafe code blocks should not be used",
        Justification = "The test passes pointers as a C caller does. They point at locals that outlive each call.")]
    public unsafe void TextAndErrorsRoundTrip()
    {
        Assert.Throws<EncoderFallbackException>(() => NativeBuffer.From("\ud800"));
        byte invalid = 255;
        try { NativeMarshal.String(&invalid, 1, "input"); Assert.Fail(); }
        catch (ArgumentException) { }
        var buffer = NativeBuffer.From("café");
        Assert.Equal("café", NativeMarshal.String(buffer.Data, nuint.MaxValue, "text"));
        NativeCommon.FreeBuffer(buffer);
        nint error = 0;
        Assert.Equal(1, NativeErrors.Capture(new ArgumentException("broken"), &error));
        Assert.Equal("broken", NativeCommon.ErrorMessage(NativeHandles.Get<NativeError>(error, "error")));
        NativeCommon.Free(error);
    }

    [Fact]
    public void ListsExposeNumbers()
    {
        var handle = NativeHandles.AddList(new[] { 17 });
        Assert.Equal(17, NativeCommon.ListGetInt(NativeHandles.Get<NativeList>(handle, "list"), 0));
        NativeCommon.Free(handle);
    }

    [Fact]
    public void BulkCopyPreservesTypeAndDoesNotWritePartialResults()
    {
        var source = new[] { 2, 4 };
        var handle = NativeHandles.AddList(source);
        var list = NativeHandles.Get<NativeList>(handle, "list");
        source[0] = 9;
        var target = new[] { -1, -1 };
        try
        {
            Assert.IsType<int[]>(list.Items);
            Assert.Throws<ArgumentException>(() => list.Copy(target.AsSpan(0, 1)));
            Assert.Throws<ArgumentException>(() => list.Copy<long>(new long[2]));
            Assert.Equal([-1, -1], target);
            Assert.Equal((nuint)2, list.Copy(target.AsSpan()));
            Assert.Equal([2, 4], target);
        }
        finally { NativeCommon.Free(handle); }
    }

    [Fact]
    public void DetectsChangedProcess()
    {
        Assert.False(NativeProcess.Forked);
        Assert.True(NativeProcess.HasForked(-1));
    }
}
