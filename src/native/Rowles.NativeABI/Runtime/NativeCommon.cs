#nullable enable
using System;
using System.Runtime.InteropServices;
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

/// <summary>The calls every library needs.</summary>
internal static unsafe class NativeCommon
{
    /// <summary>Gets the number of handles that have not been freed. Use it in tests to find leaks.</summary>
    [NativeExport("~live_handles")]
    public static int LiveHandles() => NativeHandles.Live;

    /// <summary>Frees any handle. A null handle is ignored. Does not wait: calls already using it finish normally, and the object is released after the last one. Types that need an orderly shutdown refuse, and name the function to use.</summary>
    [NativeExport("~free")]
    public static void Free(nint handle)
    {
        if (handle != 0 && NativeHandles.Peek(handle) is { } target && NativeHooks.ClosedBy(target) is { } close)
            throw new InvalidOperationException($"Release this handle with {close}, which can report a failure.");
        NativeHandles.Release(handle, dispose: true);
    }

    /// <summary>Frees memory returned in a buffer.</summary>
    [NativeExport("~buffer_free")]
    public static void FreeBuffer(in NativeBuffer buffer) => NativeMemory.Free(buffer.Data);

    /// <summary>Gets the status an error was reported with.</summary>
    [NativeExport("~error_status")]
    public static NativeStatus ErrorStatus(NativeError failure) => failure.Status;
    /// <summary>Gets the message of an error.</summary>
    [NativeExport("~error_message")]
    public static string ErrorMessage(NativeError failure) => failure.Exception.Message;
    /// <summary>Gets the managed type and stack of an error, for bug reports.</summary>
    [NativeExport("~error_detail")]
    public static string ErrorDetail(NativeError failure) => failure.Exception.ToString();

    /// <summary>Creates a cancellation signal that any thread may trigger.</summary>
    [NativeExport("~cancel_new")]
    public static NativeCancel CancelNew() => new();
    /// <summary>Asks every call that was given this signal to stop.</summary>
    [NativeExport("~cancel_trigger")]
    public static void CancelTrigger(NativeCancel cancel) => cancel.Source.Cancel();

    [NativeExport("~list_count")]
    public static int ListCount(NativeList list) => list.Items.Length;
    [NativeExport("~list_get_object")]
    public static object? ListGetObject(NativeList list, int index) => list.Items[index];
    [NativeExport("~list_get_string")]
    public static string? ListGetString(NativeList list, int index) => (string?)list.Items[index];
    [NativeExport("~list_get_int")]
    public static int ListGetInt(NativeList list, int index) => (int)list.Items[index]!;
    [NativeExport("~list_get_float")]
    public static float ListGetFloat(NativeList list, int index) => (float)list.Items[index]!;
    [NativeExport("~list_get_double")]
    public static double ListGetDouble(NativeList list, int index) => (double)list.Items[index]!;
    [NativeExport("~list_get_long")]
    public static long ListGetLong(NativeList list, int index) => (long)list.Items[index]!;
    [NativeExport("~list_get_uint")]
    public static uint ListGetUint(NativeList list, int index) => (uint)list.Items[index]!;
    [NativeExport("~list_get_ulong")]
    public static ulong ListGetUlong(NativeList list, int index) => (ulong)list.Items[index]!;
    [NativeExport("~list_get_short")]
    public static short ListGetShort(NativeList list, int index) => (short)list.Items[index]!;
    [NativeExport("~list_get_ushort")]
    public static ushort ListGetUshort(NativeList list, int index) => (ushort)list.Items[index]!;
    [NativeExport("~list_get_byte")]
    public static byte ListGetByte(NativeList list, int index) => (byte)list.Items[index]!;
    [NativeExport("~list_get_sbyte")]
    public static sbyte ListGetSbyte(NativeList list, int index) => (sbyte)list.Items[index]!;
    [NativeExport("~list_get_bool")]
    public static bool ListGetBool(NativeList list, int index) => (bool)list.Items[index]!;
    [NativeExport("~list_get_char")]
    public static char ListGetChar(NativeList list, int index) => (char)list.Items[index]!;
}
