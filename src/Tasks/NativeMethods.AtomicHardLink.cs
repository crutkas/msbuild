// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if FEATURE_WINDOWSINTEROP && NET
using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Build.Utilities;
using Microsoft.Win32.SafeHandles;
using Windows.Wdk.Storage.FileSystem;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.IO;

namespace Microsoft.Build.Tasks;

internal static partial class NativeMethods
{
    internal enum AtomicHardLinkResult
    {
        Succeeded,
        Unsupported,
        Ineligible,
        Failed
    }

    [SupportedOSPlatform("windows10.0.17763")]
    internal static unsafe AtomicHardLinkResult TryMakeAtomicHardLink(
        string destination,
        string source,
        out WIN32_ERROR error,
        out bool attempted)
    {
        error = WIN32_ERROR.ERROR_SUCCESS;
        attempted = false;

        // Leave device namespaces, UNC paths, and legacy long-path handling to CreateHardLink.
        if (!IsLocalDosPath(source) || !IsLocalDosPath(destination))
        {
            return AtomicHardLinkResult.Ineligible;
        }

        HANDLE rawHandle = PInvoke.CreateFile(
            source,
            0,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
            HANDLE.Null);
        using SafeFileHandle handle = new((IntPtr)rawHandle.Value, ownsHandle: true);
        if (handle.IsInvalid)
        {
            error = (WIN32_ERROR)Marshal.GetLastWin32Error();
            return AtomicHardLinkResult.Failed;
        }

        if (!PInvoke.GetFileInformationByHandle((HANDLE)handle.DangerousGetHandle(), out BY_HANDLE_FILE_INFORMATION information))
        {
            error = (WIN32_ERROR)Marshal.GetLastWin32Error();
            return AtomicHardLinkResult.Failed;
        }

        if (((FILE_FLAGS_AND_ATTRIBUTES)information.dwFileAttributes &
            (FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_REPARSE_POINT | FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY)) != 0)
        {
            return AtomicHardLinkResult.Ineligible;
        }

        string ntDestination = @"\??\" + destination;
        int nameBytes = checked(ntDestination.Length * sizeof(char));
        int nameOffset = checked((int)Marshal.OffsetOf<FILE_LINK_INFORMATION>(nameof(FILE_LINK_INFORMATION.FileName)));
        int size = Math.Max(sizeof(FILE_LINK_INFORMATION), checked(nameOffset + nameBytes));
        using BufferScope<byte> buffer = new(stackalloc byte[512]);
        buffer.EnsureCapacity(size);
        buffer.Slice(0, size).Clear();
        MemoryMarshal.AsBytes(ntDestination.AsSpan()).CopyTo(buffer.Slice(nameOffset, nameBytes));

        fixed (byte* pointer = buffer.AsSpan())
        {
            FILE_LINK_INFORMATION* link = (FILE_LINK_INFORMATION*)pointer;
            // Do not enable POSIX semantics, ignore-readonly, or storage-reserve overrides.
            link->Anonymous.Flags = Windows.Wdk.PInvoke.FILE_LINK_REPLACE_IF_EXISTS;
            link->RootDirectory = HANDLE.Null;
            link->FileNameLength = (uint)nameBytes;
            IO_STATUS_BLOCK statusBlock = default;
            attempted = true;
            NTSTATUS status = Windows.Wdk.PInvoke.NtSetInformationFile(
                (HANDLE)handle.DangerousGetHandle(),
                &statusBlock,
                link,
                (uint)size,
                FILE_INFORMATION_CLASS.FileLinkInformationEx);
            if (status == 0)
            {
                return AtomicHardLinkResult.Succeeded;
            }

            error = (WIN32_ERROR)PInvoke.RtlNtStatusToDosError(status);
            return error is WIN32_ERROR.ERROR_INVALID_FUNCTION or WIN32_ERROR.ERROR_NOT_SUPPORTED
                or WIN32_ERROR.ERROR_INVALID_PARAMETER or WIN32_ERROR.ERROR_CALL_NOT_IMPLEMENTED
                or WIN32_ERROR.ERROR_INVALID_LEVEL
                ? AtomicHardLinkResult.Unsupported
                : AtomicHardLinkResult.Failed;
        }
    }

    private static bool IsLocalDosPath(string path) =>
        path.Length is > 3 and < 260 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
}
#endif
