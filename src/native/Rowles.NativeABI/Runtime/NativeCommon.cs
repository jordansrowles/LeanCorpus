#nullable enable
using System;
using System.Runtime.InteropServices;
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

/// <summary>The calls every library needs.</summary>
internal static class NativeCommon
{
    [NativeExport("~abi_version")]
    public static (int Major, int Minor, int Patch) Version() => NativeHooks.AbiVersion;

    public static string ContractHash() => NativeHooks.ContractHash;
    public static string LibraryVersion() => NativeHooks.LibraryVersion;

    /// <summary>Gets the number of handles that have not been freed. Use it in tests to find leaks.</summary>
    [NativeExport("~live_handles")]
    public static int LiveHandles() => NativeHandles.Live;

    /// <summary>Frees any handle. A null handle is ignored. Does not wait: calls already using it finish normally, and the object is released after the last one. Types that need an orderly shutdown refuse, and name the function to use.</summary>
    [NativeExport("~free")]
    public static void Free(nint handle)
    {
        NativeHandles.Release(handle, dispose: true, checkClose: true);
    }

    /// <summary>Frees memory returned in a buffer.</summary>
    [NativeExport("~buffer_free")]
    public static void FreeBuffer(in NativeBuffer buffer) => buffer.Free();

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
    public static object? ListGetObject(NativeList list, int index) => list.Items.GetValue(index);
    [NativeExport("~list_get_string")]
    public static string? ListGetString(NativeList list, int index) => (string?)list.Items.GetValue(index);
    [NativeExport("~list_get_int")]
    public static int ListGetInt(NativeList list, int index) => (int)list.Items.GetValue(index)!;
    [NativeExport("~list_get_float")]
    public static float ListGetFloat(NativeList list, int index) => (float)list.Items.GetValue(index)!;
    [NativeExport("~list_get_double")]
    public static double ListGetDouble(NativeList list, int index) => (double)list.Items.GetValue(index)!;
    [NativeExport("~list_get_long")]
    public static long ListGetLong(NativeList list, int index) => (long)list.Items.GetValue(index)!;
    [NativeExport("~list_get_uint")]
    public static uint ListGetUint(NativeList list, int index) => (uint)list.Items.GetValue(index)!;
    [NativeExport("~list_get_ulong")]
    public static ulong ListGetUlong(NativeList list, int index) => (ulong)list.Items.GetValue(index)!;
    [NativeExport("~list_get_short")]
    public static short ListGetShort(NativeList list, int index) => (short)list.Items.GetValue(index)!;
    [NativeExport("~list_get_ushort")]
    public static ushort ListGetUshort(NativeList list, int index) => (ushort)list.Items.GetValue(index)!;
    [NativeExport("~list_get_byte")]
    public static byte ListGetByte(NativeList list, int index) => (byte)list.Items.GetValue(index)!;
    [NativeExport("~list_get_sbyte")]
    public static sbyte ListGetSbyte(NativeList list, int index) => (sbyte)list.Items.GetValue(index)!;
    [NativeExport("~list_get_bool")]
    public static bool ListGetBool(NativeList list, int index) => (bool)list.Items.GetValue(index)!;
    [NativeExport("~list_get_char")]
    public static char ListGetChar(NativeList list, int index) => (char)list.Items.GetValue(index)!;

    [NativeExport("~list_get_nuint")]
    public static nuint ListGetNuint(NativeList list, int index) => (nuint)list.Items.GetValue(index)!;

    [NativeExport("~list_copy_bool")]
    public static void ListCopyBool(NativeList list, Span<byte> destination, out nuint written) =>
        written = list.Copy(MemoryMarshal.Cast<byte, bool>(destination));

    [NativeExport("~list_copy_char")]
    public static void ListCopyChar(NativeList list, Span<ushort> destination, out nuint written) =>
        written = list.Copy(MemoryMarshal.Cast<ushort, char>(destination));

    [NativeExport("~list_copy_int")]
    public static void ListCopyInt(NativeList list, Span<int> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_float")]
    public static void ListCopyFloat(NativeList list, Span<float> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_double")]
    public static void ListCopyDouble(NativeList list, Span<double> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_long")]
    public static void ListCopyLong(NativeList list, Span<long> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_uint")]
    public static void ListCopyUint(NativeList list, Span<uint> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_ulong")]
    public static void ListCopyUlong(NativeList list, Span<ulong> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_short")]
    public static void ListCopyShort(NativeList list, Span<short> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_ushort")]
    public static void ListCopyUshort(NativeList list, Span<ushort> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_byte")]
    public static void ListCopyByte(NativeList list, Span<byte> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_sbyte")]
    public static void ListCopySbyte(NativeList list, Span<sbyte> destination, out nuint written) =>
        written = list.Copy(destination);

    [NativeExport("~list_copy_nuint")]
    public static void ListCopyNuint(NativeList list, Span<nuint> destination, out nuint written) =>
        written = list.Copy(destination);
}
